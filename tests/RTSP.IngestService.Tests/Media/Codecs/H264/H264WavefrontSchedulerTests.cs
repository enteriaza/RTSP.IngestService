// Stage 3b correctness tests of the threaded wavefront scheduler with real helper threads and fake jobs. Each test
// coordinates helpers with events (a probe hold blocks a helper at a precise point outside the lock), never with
// sleeps; timeouts only turn a hang into a failure. Every test ends by disposing the scheduler and checking that every
// helper thread joined, that no grant, reservation, budget unit or attachment leaked, that the fake jobs saw no
// protocol violation, and that the exact-once accounting ledger balances: macroblocks completed by helpers equal the
// macroblocks charged plus those discarded for a stated reason (stale incarnation, retirement).

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using RTSP.IngestService.Media.Codecs.Video.H264.Encoder;

namespace RTSP.IngestService.Tests.Media.Codecs.H264;

/// <summary>Correctness of the threaded wavefront scheduler shell.</summary>
public sealed class H264WavefrontSchedulerTests
{
    /// <summary>The build configuration.</summary>
#if DEBUG
    internal const string Configuration = "Debug";
#else
    internal const string Configuration = "Release";
#endif

    /// <summary>Serializes evidence file appends.</summary>
    private static readonly Lock EvidenceGate = new();

    // ---------------------------------------------------------------- lifecycle

    /// <summary>Helpers start, park, and are all joined by Dispose; the park events are disposed with no owner registered.</summary>
    [Fact]
    public void Startup_HelpersParkAndDisposeJoinsEveryThread()
    {
        var x = new Scope(slots: 4, helpers: 4);
        Assert.True(SchedulerLedger.WaitUntil(() => Volatile.Read(ref x.Probe.Results[(int)WavefrontInstructionKind.Park]) >= 4), "every helper parked");
        Assert.True(x.Scheduler.Inspect(static a => Enumerable.Range(0, a.HelperCount).All(h => a.GetHelper(h).Status == WavefrontHelperStatus.Parked)));
        x.Check();
        x.Finish();
        Assert.True(x.Scheduler.EventsDisposed);
        Assert.True(x.Scheduler.Inspect(static a => Enumerable.Range(0, a.HelperCount).All(h => a.GetHelper(h).Status == WavefrontHelperStatus.Exited)));
    }

    /// <summary>A publication while every helper is parked wakes them; helpers attach, work, detach and re-park, picture after picture, and every helper-coded row is charged once.</summary>
    [Fact]
    public void Publication_GrantWakeAttachWorkDetachRepark()
    {
        var x = new Scope(slots: 2, helpers: 3);
        Assert.True(SchedulerLedger.WaitUntil(() => Volatile.Read(ref x.Probe.Results[(int)WavefrontInstructionKind.Park]) >= 3), "every helper parked");
        var owner = x.Owner(cap: 3).Register();
        for (var p = 0; p < 20; p++)
        {
            owner.Publish(rows: 100);
            owner.Complete(code: false);
            x.WaitIdle();
            x.Check();
        }

        Assert.Equal(2_000, owner.Job.HelperRows);
        Assert.Equal(owner.Job.HelperMacroblocks, x.Charged(owner.Slot));
        Assert.True(owner.Job.Attaches >= 20);
        Assert.InRange(owner.Job.MaxAttached, 1, 3);
        owner.Deregister();
        x.Finish();
    }

    /// <summary>A failure inside a job is recorded in the job, the helper detaches, reports its completed rows and keeps serving; it does not retire.</summary>
    [Fact]
    public void JobFault_IsRecordedInTheJobAndTheHelperKeepsServing()
    {
        var x = new Scope(slots: 2, helpers: 1);
        var owner = x.Owner(cap: 1);
        owner.Job.ThrowAtHelperUnit = 3;
        owner.Register();
        owner.Publish(rows: 50);
        owner.Complete(code: false);
        Assert.Equal(1, owner.Job.Failures);
        Assert.IsType<InvalidOperationException>(owner.Job.Failure);
        x.WaitIdle();
        Assert.Equal(1, x.Scheduler.JobFaults);
        Assert.Equal(0, x.Scheduler.SchedulerFaults);
        Assert.Equal(2, owner.Job.HelperRows);
        Assert.Equal(owner.Job.HelperMacroblocks, x.Charged(owner.Slot));
        Assert.Equal(1, x.Scheduler.Inspect(static a => a.RunningHelpers));

        owner.Publish(rows: 20);
        owner.Complete(code: false);
        Assert.Equal(22, owner.Job.HelperRows);
        owner.Deregister();
        x.Finish();
    }

    /// <summary>
    /// A scheduler fault (outside a job) retires the helper on every path — not attached, attached, migrating — releasing
    /// its grant, reservation and budget unit exactly once and discarding its pending service; a second Retire is refused
    /// and other helpers keep serving.
    /// </summary>
    /// <param name="path">Where the fault happens.</param>
    [Theory]
    [InlineData("NotAttached")]
    [InlineData("Attached")]
    [InlineData("Migrating")]
    public void SchedulerFault_RetiresTheHelperAndReleasesExactlyOnce(string path)
    {
        var migrating = path == "Migrating";
        var x = new Scope(slots: 3, helpers: migrating ? 1 : 2, processors: migrating ? 4 : 64);
        var last = new WavefrontInstructionKind[2];
        x.Probe.AfterSection = (h, _, r) => last[h] = r;
        var injected = 0;
        var a = x.Owner(cap: migrating ? 1 : 2);
        switch (path)
        {
            case "NotAttached":
                a.Job.AttachFaults = 1;
                break;
            case "Attached":
                x.Probe.AfterActivity = (_, activity) =>
                {
                    if (activity == H264WavefrontHelperActivity.Unit && Interlocked.Exchange(ref injected, 1) == 0)
                    {
                        throw new InvalidOperationException("Injected scheduler fault while attached.");
                    }
                };
                break;
            default:
                x.Probe.AfterActivity = (h, activity) =>
                {
                    if (activity == H264WavefrontHelperActivity.Detach && last[h] == WavefrontInstructionKind.DetachThenCommit && Interlocked.Exchange(ref injected, 1) == 0)
                    {
                        throw new InvalidOperationException("Injected scheduler fault while migrating.");
                    }
                };
                break;
        }

        a.Register();
        TestOwner? b = null;
        if (migrating)
        {
            b = x.Owner(cap: 1).Register();
            a.Publish(rows: 10_000_000);
            Assert.True(a.Job.AttachedSignal.Wait(SchedulerLedger.Patience, TestContext.Current.CancellationToken));
            b.Publish(rows: 50);
        }
        else
        {
            a.Publish(rows: 400);
        }

        Assert.True(SchedulerLedger.WaitUntil(() => x.Scheduler.SchedulerFaults == 1), "the fault retired a helper");
        Assert.True(SchedulerLedger.WaitUntil(() => x.Scheduler.LiveHelperThreads == x.Scheduler.HelperCount - 1), "the retired helper's thread ended");
        var retired = x.Scheduler.Inspect(static a => Enumerable.Range(0, a.HelperCount).Single(h => a.GetHelper(h).Status == WavefrontHelperStatus.Retired));
        Assert.False(x.Scheduler.Inspect(a => a.Retire(retired)), "a second retirement is refused");
        Assert.Equal(x.Scheduler.HelperCount - 1, x.Scheduler.Inspect(static a => a.RunningHelpers));
        x.Check();

        if (migrating)
        {
            var (source, destination, busy) = x.Scheduler.Inspect(al => (al.GetSlot(a.Slot), al.GetSlot(b!.Slot), al.Busy));
            Assert.Equal((0, 0, 0), (source.Granted, destination.Incoming, busy));
            Assert.NotEqual(0, destination.Ticket);
            a.CloseAndUnpublish();
            b!.CloseAndUnpublish();
            b.Deregister();
        }
        else
        {
            a.Complete(code: false);
            x.WaitIdle();
            Assert.Equal(path == "Attached" ? a.Job.RowWidth : 0, x.Scheduler.DiscardedPendingMacroblocks);
            Assert.Equal(a.Job.Attaches, a.Job.Detaches);
        }

        a.Deregister();
        x.Finish();
    }

    /// <summary>DeregisterOwner is refused with no owner registered, never goes below zero and restores the budget.</summary>
    [Fact]
    public void DeregisterOwner_IsRefusedWithoutAnOwnerAndNeverGoesNegative()
    {
        var x = new Scope(slots: 2, helpers: 2, processors: 8);
        Assert.False(x.Scheduler.DeregisterOwner());
        Assert.Equal((0, 2), x.Scheduler.Inspect(static a => (a.ActiveOwners, a.Budget)));
        Assert.True(x.Scheduler.RegisterOwner());
        Assert.True(x.Scheduler.RegisterOwner());
        Assert.Equal((2, 2), x.Scheduler.Inspect(static a => (a.ActiveOwners, a.Budget)));
        Assert.True(x.Scheduler.DeregisterOwner());
        Assert.True(x.Scheduler.DeregisterOwner());
        Assert.False(x.Scheduler.DeregisterOwner());
        Assert.False(x.Scheduler.DeregisterOwner());
        Assert.Equal((0, 2), x.Scheduler.Inspect(static a => (a.ActiveOwners, a.Budget)));
        x.Finish();
    }

    /// <summary>Racing registrations, deregistrations and duplicate deregistrations from eight threads balance exactly; the count and budget stay consistent throughout.</summary>
    [Fact]
    public void DeregisterOwner_RacingAndDuplicateDeregistrationsBalanceExactly()
    {
        const int Threads = 8;
        const int Iterations = 2_000;
        var x = new Scope(slots: 2, helpers: 2, processors: 8);
        var registered = 0;
        var deregistered = 0;
        var refused = 0;
        var inconsistent = 0;
        var stop = 0;
        using var start = new Barrier(Threads + 1);
        var workers = Enumerable.Range(0, Threads).Select(t => new Thread(() =>
        {
            start.SignalAndWait(TestContext.Current.CancellationToken);
            for (var i = 0; i < Iterations; i++)
            {
                if (x.Scheduler.RegisterOwner())
                {
                    Interlocked.Increment(ref registered);
                }

                Interlocked.Increment(ref x.Scheduler.DeregisterOwner() ? ref deregistered : ref refused);
                if (i % 7 == t % 7)
                {
                    Interlocked.Increment(ref x.Scheduler.DeregisterOwner() ? ref deregistered : ref refused);
                }
            }
        })).ToArray();
        var checker = new Thread(() =>
        {
            while (Volatile.Read(ref stop) == 0)
            {
                if (!x.Scheduler.Inspect(static a => a.ActiveOwners >= 0 && a.Budget == Math.Clamp(8 - a.ActiveOwners, 0, a.RunningHelpers)))
                {
                    Interlocked.Increment(ref inconsistent);
                }
            }
        });
        foreach (var w in workers)
        {
            w.Start();
        }

        checker.Start();
        start.SignalAndWait(TestContext.Current.CancellationToken);
        foreach (var w in workers)
        {
            Assert.True(w.Join(SchedulerLedger.Patience));
        }

        Volatile.Write(ref stop, 1);
        checker.Join();
        Assert.Equal(0, inconsistent);
        Assert.Equal(Threads * Iterations, registered);
        Assert.Equal(registered, deregistered);
        Assert.True(refused > 0, "duplicate deregistrations were refused");
        Assert.Equal((0, 2), x.Scheduler.Inspect(static a => (a.ActiveOwners, a.Budget)));
        Report($"DeregisterOwner race {Configuration}: {Threads} threads x {Iterations} iterations, {registered} registrations, {deregistered} deregistrations, {refused} refused, 0 inconsistent snapshots");
        x.Finish();
    }

    /// <summary>With an owner still registered at Dispose the park events stay undisposed; the last owner's deregistration disposes them once.</summary>
    [Fact]
    public void DeregisterOwner_AfterDisposeDisposesTheParkEventsOnce()
    {
        var x = new Scope(slots: 1, helpers: 2);
        Assert.True(x.Scheduler.RegisterOwner());
        x.Scheduler.Dispose();
        Assert.True(x.Scheduler.Joined);
        Assert.False(x.Scheduler.EventsDisposed);
        Assert.True(x.Scheduler.DeregisterOwner());
        Assert.True(x.Scheduler.EventsDisposed);
        Assert.False(x.Scheduler.DeregisterOwner());
        x.Scheduler.Dispose();
        x.Finish();
    }

    // ---------------------------------------------------------------- stale grants and attachment

    /// <summary>
    /// A grant whose slot is deregistered and reused before the helper attaches resolves to the old job, which refuses it;
    /// the release is a no-op on the new incarnation, the budget unit is released once, and the helper then serves the new
    /// incarnation with its own grant. The new job never sees the stale grant.
    /// </summary>
    [Fact]
    public void StaleGrant_SlotDeregisteredAndReusedBeforeAttach()
    {
        var x = new Scope(slots: 1, helpers: 1);
        var hold = x.Probe.Arm(static (_, _, r, _) => r == WavefrontInstructionKind.Attach);
        var first = x.Owner(cap: 1).Register();
        first.Publish(rows: 10);
        hold.WaitReached();

        first.CloseAndUnpublish();
        first.Deregister();
        var second = x.Owner(cap: 1).Register();
        Assert.Equal(first.Slot, second.Slot);
        Assert.NotEqual(first.Version, second.Version);
        second.Publish(rows: 10);
        Assert.Equal((0, 0, 1), x.Scheduler.Inspect(a => (a.GetSlot(second.Slot).Granted, a.GetSlot(second.Slot).Incoming, a.Busy)));
        hold.Release();

        second.Complete(code: false);
        x.WaitIdle();
        Assert.Equal((1, 0), (first.Job.RefusedClosed, first.Job.Attaches));
        Assert.Equal(0, second.Job.RefusedVersion);
        Assert.Equal([1L], second.Job.AttachGenerations.Distinct());
        Assert.Equal(10, second.Job.HelperRows);
        x.Check();
        second.Deregister();
        x.Finish();
    }

    /// <summary>A grant whose picture is replaced by a new generation before the helper attaches is refused by the job; the helper re-selects and attaches to the new generation only.</summary>
    /// <param name="coalesced">Whether the unpublish and the new publication are absorbed together.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StaleGrant_GenerationChangesBeforeAttach(bool coalesced)
    {
        var x = new Scope(slots: 1, helpers: 1);
        var hold = x.Probe.Arm(static (_, _, r, _) => r == WavefrontInstructionKind.Attach);
        var owner = x.Owner(cap: 1).Register();
        owner.Publish(rows: 10);
        hold.WaitReached();

        owner.CloseAndUnpublish();
        if (!coalesced)
        {
            AbsorbNow(x);
        }

        owner.Publish(rows: 10);
        hold.Release();
        owner.Complete(code: false);
        x.WaitIdle();
        Assert.Equal(1, owner.Job.RefusedGeneration);
        Assert.Equal([2L], owner.Job.AttachGenerations.Distinct());
        Assert.Equal(10, owner.Job.HelperRows);
        owner.Deregister();
        x.Finish();
    }

    /// <summary>
    /// A helper granted while parked, whose slot retries (unpublish, then the next generation) before the helper wakes,
    /// keeps its grant and attaches to the retry generation; it never attaches to the previous one. Coalesced or absorbed
    /// separately, the outcome is the same.
    /// </summary>
    /// <param name="coalesced">Whether the unpublish and the retry publication are absorbed together.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GrantedWhileParked_RetryBeforeWakeAttachesToTheRetryGeneration(bool coalesced)
    {
        var x = new Scope(slots: 3, helpers: 2);
        var a = x.Owner(cap: 1, unitTicks: Ticks(20)).Register();
        var b = x.Owner(cap: 1).Register();
        a.Publish(rows: 10_000_000);
        Assert.True(a.Job.AttachedSignal.Wait(SchedulerLedger.Patience, TestContext.Current.CancellationToken));
        var worker = x.Scheduler.Inspect(static al => Enumerable.Range(0, al.HelperCount).Single(h => al.GetHelper(h).Status == WavefrontHelperStatus.Assigned));
        var parked = 1 - worker;

        // Hold the parked helper as soon as it next wakes, before its own section; then the working helper's boundary
        // absorbs b's publication and grants the held helper while it is still parked.
        var heldParked = x.Probe.Arm((h, _, _, activity) => h == parked && activity == H264WavefrontHelperActivity.Parked);
        heldParked.WaitReached();
        b.Publish(rows: 20);
        Assert.True(SchedulerLedger.WaitUntil(() => x.Scheduler.Inspect(al => al.GetHelper(parked).Status == WavefrontHelperStatus.Assigned)), "the parked helper was granted by another helper's section");
        Assert.Equal((b.Slot, 1L), x.Scheduler.Inspect(al => (al.GetHelper(parked).SourceSlot, al.GetHelper(parked).SourceGeneration)));

        // Hold the working helper too, so nothing absorbs the retry until the parked helper wakes.
        var heldWorker = x.Probe.Arm((h, _, _, activity) => h == worker && activity == H264WavefrontHelperActivity.Unit);
        heldWorker.WaitReached();
        b.CloseAndUnpublish();
        if (!coalesced)
        {
            AbsorbNow(x);
        }

        b.Publish(rows: 20);
        heldParked.Release();
        Assert.True(b.Job.AttachedSignal.Wait(SchedulerLedger.Patience, TestContext.Current.CancellationToken));
        Assert.Equal([2L], b.Job.AttachGenerations.Distinct());
        Assert.Equal(0, b.Job.RefusedGeneration);
        heldWorker.Release();

        b.Complete(code: false);
        a.CloseAndUnpublish();
        x.WaitIdle();
        x.Check();
        a.Deregister();
        b.Deregister();
        x.Finish();
    }

    /// <summary>
    /// A stale owner of a deregistered incarnation that posts after its slot was reused cannot publish, withdraw or
    /// overwrite anything: before the new incarnation's first post its word names another incarnation and the allocator
    /// ignores it; after that post the mailbox guard refuses the write. The live picture is served by helpers alone.
    /// </summary>
    /// <param name="afterLivePost">Whether the stale posts follow the live incarnation's publication.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StaleIncarnationMail_IsRejected(bool afterLivePost)
    {
        var x = new Scope(slots: 1, helpers: 1);
        var stale = x.Owner(cap: 1).Register();
        stale.Deregister();
        var live = x.Owner(cap: 1).Register();
        Assert.Equal(stale.Slot, live.Slot);
        if (afterLivePost)
        {
            live.Publish(rows: 20);
            x.Scheduler.Unpublish(stale.Slot, stale.Version, 1);
            x.Scheduler.Publish(stale.Slot, stale.Version, 5);
        }
        else
        {
            x.Scheduler.Publish(stale.Slot, stale.Version, 5);
            AbsorbNow(x);
            Assert.False(x.Scheduler.Inspect(a => a.GetSlot(live.Slot).Published));
            live.Publish(rows: 20);
        }

        live.Complete(code: false);
        x.WaitIdle();
        Assert.Equal(0, stale.Job.Attaches + stale.Job.RefusedVersion + stale.Job.RefusedClosed + stale.Job.RefusedGeneration);
        Assert.Equal(20, live.Job.HelperRows);
        Assert.Equal([1L], live.Job.AttachGenerations.Distinct());
        live.Deregister();
        x.Finish();
    }

    /// <summary>A publication written after a section's absorption, before its decision, is not lost: the next section absorbs it and the picture is served by helpers alone.</summary>
    [Fact]
    public void Publication_BetweenAbsorptionAndDecisionIsAbsorbedNext()
    {
        var x = new Scope(slots: 2, helpers: 1);
        var owner = x.Owner(cap: 1).Register();
        owner.BeginOnly(rows: 30);
        var fired = 0;
        var observed = -1;
        x.Probe.AfterSection = (_, _, r) =>
        {
            if (Volatile.Read(ref fired) == 1)
            {
                Interlocked.CompareExchange(ref observed, (int)r, -1);
            }
        };
        x.AfterAbsorb = _ =>
        {
            if (Interlocked.Exchange(ref fired, 1) == 0)
            {
                owner.PostPublish();
            }
        };

        owner.Complete(code: false);
        Assert.Equal((int)WavefrontInstructionKind.Park, Volatile.Read(ref observed));
        Assert.Equal(30, owner.Job.HelperRows);
        x.AfterAbsorb = null;
        x.WaitIdle();
        owner.Deregister();
        x.Finish();
    }

    // ---------------------------------------------------------------- migration

    /// <summary>
    /// Two-phase migration with a real helper (H = 1): the destination reservation is visible (occupancy = cap) while the
    /// helper is still attached to its source, and each event between the phases resolves as the allocator specifies;
    /// claims, the budget unit and service are released or converted exactly once.
    /// </summary>
    /// <param name="variant">The event between the phases.</param>
    [Theory]
    [InlineData("Commit")]
    [InlineData("DestinationUnpublished")]
    [InlineData("DestinationReused")]
    [InlineData("DestinationNewGeneration")]
    [InlineData("BudgetReduced")]
    [InlineData("SourceCompleted")]
    [InlineData("Shutdown")]
    public void Migration_EventsBetweenThePhases(string variant)
    {
        var x = new Scope(slots: 3, helpers: 1, processors: 4);
        var last = new WavefrontInstructionKind[1];
        x.Probe.AfterSection = (h, _, r) => last[h] = r;
        var afterDetach = variant == "SourceCompleted";
        var hold = afterDetach
            ? x.Probe.Arm((h, _, _, activity) => activity == H264WavefrontHelperActivity.Detach && last[h] == WavefrontInstructionKind.DetachThenCommit)
            : x.Probe.Arm(static (_, _, r, _) => r == WavefrontInstructionKind.DetachThenCommit);
        var a = x.Owner(cap: 1).Register();
        var b = x.Owner(cap: 1).Register();
        a.Publish(rows: 10_000_000);
        Assert.True(a.Job.AttachedSignal.Wait(SchedulerLedger.Patience, TestContext.Current.CancellationToken));
        b.Publish(rows: 50);
        hold.WaitReached();

        var (helper, source, destination) = x.Scheduler.Inspect(al => (al.GetHelper(0), al.GetSlot(a.Slot), al.GetSlot(b.Slot)));
        Assert.Equal((WavefrontHelperStatus.Migrating, a.Slot, b.Slot), (helper.Status, helper.SourceSlot, helper.DestinationSlot));
        Assert.Equal((1, 1, 1), (destination.Incoming, destination.Occupancy, destination.Cap));
        Assert.Equal(1, source.Granted);
        Assert.Equal(afterDetach ? 0 : 1, a.Job.Attached);
        x.Check();

        TestOwner? c = null;
        switch (variant)
        {
            case "DestinationUnpublished":
                b.CloseAndUnpublish();
                break;
            case "DestinationReused":
                b.CloseAndUnpublish();
                b.Deregister();
                c = x.Owner(cap: 1).Register();
                Assert.Equal(b.Slot, c.Slot);
                c.Publish(rows: 50);
                break;
            case "DestinationNewGeneration":
                b.CloseAndUnpublish();
                b.Publish(rows: 50);
                break;
            case "BudgetReduced":
                Assert.True(x.Scheduler.RegisterOwner());
                Assert.True(x.Scheduler.RegisterOwner());
                Assert.Equal(0, x.Scheduler.Inspect(static al => al.Budget));
                break;
            case "SourceCompleted":
                a.CloseAndUnpublish();
                break;
            case "Shutdown":
                x.Scheduler.Shutdown();
                break;
        }

        hold.Release();
        switch (variant)
        {
            case "Commit" or "SourceCompleted":
                b.Complete(code: false);
                Assert.Equal([1L], b.Job.AttachGenerations.Distinct());
                Assert.Equal(50, b.Job.HelperRows);
                break;
            case "DestinationNewGeneration":
                b.Complete(code: false);
                Assert.Equal([2L], b.Job.AttachGenerations.Distinct());
                break;
            case "DestinationUnpublished":
                Assert.True(SchedulerLedger.WaitUntil(() => x.Scheduler.Inspect(al => al.GetHelper(0).Status == WavefrontHelperStatus.Assigned && al.GetHelper(0).SourceSlot == a.Slot)), "the aborted helper re-selected the source");
                Assert.Equal(0, b.Job.Attaches);
                break;
            case "DestinationReused":
                c!.Complete(code: false);
                Assert.Equal(0, b.Job.Attaches);
                Assert.Equal(0, c.Job.RefusedVersion);
                break;
            case "BudgetReduced":
                Assert.True(SchedulerLedger.WaitUntil(() => x.Scheduler.Inspect(static al => al.Busy == 0 && al.GetHelper(0).Status == WavefrontHelperStatus.Parked)), "the recalled helper parked");
                Assert.Equal(0, b.Job.Attaches);
                Assert.True(x.Scheduler.DeregisterOwner());
                Assert.True(x.Scheduler.DeregisterOwner());
                b.Complete(code: false);
                break;
            case "Shutdown":
                Assert.True(SchedulerLedger.WaitUntil(() => x.Scheduler.Inspect(static al => al.GetHelper(0).Status == WavefrontHelperStatus.Exited)), "the helper exited at its commit");
                Assert.Equal(0, b.Job.Attaches);
                break;
        }

        x.Check();
        var after = x.Scheduler.Inspect(al => al.GetSlot(b.Slot));
        Assert.True(after.Incoming == 0, "the reservation was converted or released");
        if (variant != "SourceCompleted")
        {
            a.CloseAndUnpublish();
        }

        if (variant is "Commit" or "SourceCompleted" or "DestinationNewGeneration" or "BudgetReduced")
        {
            b.Deregister();
        }
        else if (variant is "DestinationUnpublished" or "Shutdown")
        {
            if (variant == "Shutdown")
            {
                b.CloseAndUnpublish();
            }

            b.Deregister();
        }

        c?.Deregister();
        x.WaitIdle();
        a.Deregister();
        x.Finish();
    }

    // ---------------------------------------------------------------- concurrent publication

    /// <summary>
    /// Twelve owners publish concurrently (helpers-only pictures, owner-coded pictures, retries that coalesce an
    /// unpublish with the next generation, abandoned pictures, re-registrations) while a checker verifies the allocator
    /// invariants under the lock. A lost publication would leave a helpers-only picture unserved; a duplicate grant would
    /// show as a cap refusal, a double attachment or an I3/I5 failure. With idle slots the active owners span two dirty words.
    /// </summary>
    /// <param name="seed">The seed.</param>
    /// <param name="idleSlots">Registered slots that never publish, below the active ones.</param>
    [Theory]
    [InlineData(1, 0)]
    [InlineData(7, 60)]
    [InlineData(42, 0)]
    public void ConcurrentPublication_NoLostPublicationAndNoDuplicateGrant(int seed, int idleSlots)
    {
        const int Owners = 12;
        const int Pictures = 150;
        var x = new Scope(slots: idleSlots + Owners, helpers: 7);
        for (var i = 0; i < idleSlots; i++)
        {
            Assert.Equal(WavefrontRegistrationOutcome.Registered, x.Scheduler.RegisterSlot(new FakeSchedulerJob(x.Ledger), 1).Outcome);
        }

        var errors = new ConcurrentQueue<string>();
        var stop = 0;
        var checks = 0;
        var started = Stopwatch.GetTimestamp();
        var checker = new Thread(() =>
        {
            while (Volatile.Read(ref stop) == 0)
            {
                if (x.Scheduler.Inspect(a => SchedulerChecks.Check(a, x.Ledger)) is { } violation)
                {
                    errors.Enqueue(violation);
                }

                checks++;
            }
        });
        var modes = new int[4];
        var owners = Enumerable.Range(0, Owners).Select(i => new Thread(() =>
        {
            try
            {
                var random = new Random((seed * 1_000) + i);
                var owner = x.Owner(cap: random.Next(1, 4)).Register();
                for (var p = 0; p < Pictures; p++)
                {
                    if (random.Next(25) == 0)
                    {
                        owner.Deregister();
                        owner = x.Owner(cap: random.Next(1, 4)).Register();
                    }

                    var rows = random.Next(1, 40);
                    var mode = random.Next(4);
                    Interlocked.Increment(ref modes[mode]);
                    owner.Publish(rows);
                    switch (mode)
                    {
                        case 0:
                            owner.Complete(code: false);
                            break;
                        case 1:
                            owner.Complete(code: true);
                            break;
                        case 2:
                            owner.CloseAndUnpublish();
                            owner.Publish(rows);
                            owner.Complete(code: false);
                            break;
                        default:
                            owner.CloseAndUnpublish();
                            break;
                    }
                }

                owner.Deregister();
            }
            catch (Exception e)
            {
                errors.Enqueue($"owner {i}: {e.Message}");
            }
        })).ToArray();
        checker.Start();
        foreach (var o in owners)
        {
            o.Start();
        }

        foreach (var o in owners)
        {
            Assert.True(o.Join(TimeSpan.FromMinutes(2)), "every owner finished");
        }

        Volatile.Write(ref stop, 1);
        checker.Join();
        Assert.True(errors.IsEmpty, string.Join(Environment.NewLine, errors.Take(5)));
        x.WaitIdle();
        var elapsed = Stopwatch.GetElapsedTime(started);
        var sections = x.Probe.Sections.Sum();
        Report($"concurrent publication seed={seed} idleSlots={idleSlots} {Configuration}: {Owners} owners x {Pictures} pictures (helpers-only {modes[0]}, owner-coded {modes[1]}, retry {modes[2]}, abandoned {modes[3]}), {sections} sections, {checks} invariant snapshots, {x.Scheduler.Inspect(static a => a.GrantSeq)} grants and reservations, 0 violations, {elapsed.TotalSeconds:F1} s");
        x.Finish();
    }

    // ---------------------------------------------------------------- shutdown and disposal

    /// <summary>Shutdown with a helper granted but not yet attached: it attaches (the picture is open), checks urgent before its first claim, detaches and exits without coding.</summary>
    [Fact]
    public void Shutdown_AssignedNotAttached()
    {
        var x = new Scope(slots: 1, helpers: 1);
        var hold = x.Probe.Arm(static (_, _, r, _) => r == WavefrontInstructionKind.Attach);
        var owner = x.Owner(cap: 1).Register();
        owner.Publish(rows: 20);
        hold.WaitReached();
        x.Scheduler.Shutdown();
        hold.Release();
        Assert.True(SchedulerLedger.WaitUntil(() => x.Scheduler.LiveHelperThreads == 0), "the helper exited");
        Assert.Equal((1, 1, 0L), (owner.Job.Attaches, owner.Job.Detaches, owner.Job.HelperRows));
        owner.Complete(code: true);
        owner.Deregister();
        x.Finish();
    }

    /// <summary>Shutdown with attached helpers: they detach at their next boundary and exit; the owner finishes the picture alone.</summary>
    [Fact]
    public void Shutdown_AttachedHelpers()
    {
        var x = new Scope(slots: 1, helpers: 3);
        var owner = x.Owner(cap: 3, unitTicks: Ticks(50)).Register();
        owner.Publish(rows: 2_000);
        Assert.True(owner.Job.AttachedSignal.Wait(SchedulerLedger.Patience, TestContext.Current.CancellationToken));
        x.Scheduler.Shutdown();
        owner.Complete(code: true);
        Assert.True(SchedulerLedger.WaitUntil(() => x.Scheduler.LiveHelperThreads == 0), "every helper exited");
        Assert.True(owner.Job.HelperRows > 0);
        owner.Deregister();
        x.Finish();
    }

    /// <summary>Shutdown, Dispose and further shutdowns and disposals are idempotent; events are disposed once.</summary>
    [Fact]
    public void Shutdown_AndDispose_AreRepeatable()
    {
        var x = new Scope(slots: 2, helpers: 3);
        var owner = x.Owner(cap: 2).Register();
        owner.Publish(rows: 100);
        owner.Complete(code: true);
        x.Scheduler.Shutdown();
        x.Scheduler.Shutdown();
        x.Scheduler.Dispose();
        x.Scheduler.Dispose();
        Assert.True(x.Scheduler.Joined);
        Assert.False(x.Scheduler.EventsDisposed);
        owner.Deregister();
        Assert.True(x.Scheduler.EventsDisposed);
        x.Scheduler.Shutdown();
        x.Scheduler.Dispose();
        Assert.False(x.Scheduler.RegisterOwner());
        Assert.Equal(WavefrontRegistrationOutcome.Stopping, x.Scheduler.RegisterSlot(new FakeSchedulerJob(x.Ledger), 1).Outcome);
        x.Finish();
    }

    /// <summary>
    /// A permanently stalled helper is not terminated: Dispose returns at its deadline with the thread alive and the park
    /// events intact; once the stall ends, the helper leaves at its next boundary and a later Dispose joins it.
    /// </summary>
    [Fact]
    public void Shutdown_StalledHelperBlocksJoinUntilItResumes()
    {
        var x = new Scope(slots: 1, helpers: 1, joinTimeout: TimeSpan.FromMilliseconds(200));
        var owner = x.Owner(cap: 1);
        using var stall = new ManualResetEventSlim(false);
        owner.Job.UnitGate = stall;
        owner.Register();
        owner.Publish(rows: 10);
        Assert.True(owner.Job.StallReached.Wait(SchedulerLedger.Patience, TestContext.Current.CancellationToken));

        var started = Stopwatch.GetTimestamp();
        x.Scheduler.Dispose();
        var waited = Stopwatch.GetElapsedTime(started);
        Assert.False(x.Scheduler.Joined);
        Assert.Equal(1, x.Scheduler.LiveHelperThreads);
        Assert.False(x.Scheduler.EventsDisposed);
        Assert.True(waited >= TimeSpan.FromMilliseconds(150), $"Dispose waited {waited.TotalMilliseconds:F0} ms");

        owner.Job.UnitGate = null;
        stall.Set();
        owner.Complete(code: true);
        Assert.True(SchedulerLedger.WaitUntil(() => x.Scheduler.LiveHelperThreads == 0), "the helper exited after the stall");
        owner.Deregister();
        x.Finish();
        Assert.True(x.Scheduler.EventsDisposed);
    }

    /// <summary>
    /// Shutdown races publication by four owners and slot/owner registration churn: no exception escapes, registration
    /// is refused once stopping, owners finish their pictures alone, every helper joins and the events are disposed after
    /// the last owner leaves.
    /// </summary>
    /// <param name="seed">The seed.</param>
    [Theory]
    [InlineData(3)]
    [InlineData(11)]
    public void Shutdown_RacingPublicationAndRegistration(int seed)
    {
        var x = new Scope(slots: 8, helpers: 4);
        var errors = new ConcurrentQueue<string>();
        var pictures = 0;
        var refusedAfterStop = 0;
        using var registered = new CountdownEvent(4);
        var owners = Enumerable.Range(0, 4).Select(i => new Thread(() =>
        {
            try
            {
                var random = new Random((seed * 100) + i);
                var owner = x.Owner(cap: 2).Register();
                registered.Signal();
                for (var p = 0; p < 200; p++)
                {
                    owner.Publish(random.Next(1, 30));
                    owner.Complete(code: true);
                    Interlocked.Increment(ref pictures);
                }

                owner.Deregister();
            }
            catch (Exception e)
            {
                errors.Enqueue($"owner {i}: {e}");
            }
        })).ToArray();
        var churn = new Thread(() =>
        {
            try
            {
                while (true)
                {
                    if (!x.Scheduler.RegisterOwner())
                    {
                        Assert.True(x.Scheduler.Stopping);
                        Assert.Equal(WavefrontRegistrationOutcome.Stopping, x.Scheduler.RegisterSlot(new FakeSchedulerJob(x.Ledger), 1).Outcome);
                        Interlocked.Increment(ref refusedAfterStop);
                        return;
                    }

                    var registration = x.Scheduler.RegisterSlot(new FakeSchedulerJob(x.Ledger), 1);
                    if (registration.Outcome == WavefrontRegistrationOutcome.Registered)
                    {
                        Assert.True(x.Scheduler.DeregisterSlot(registration.Slot, registration.Version));
                    }

                    Assert.True(x.Scheduler.DeregisterOwner());
                }
            }
            catch (Exception e)
            {
                errors.Enqueue($"churn: {e}");
            }
        });
        foreach (var o in owners)
        {
            o.Start();
        }

        churn.Start();
        Assert.True(registered.Wait(SchedulerLedger.Patience, TestContext.Current.CancellationToken));
        Assert.True(SchedulerLedger.WaitUntil(() => Volatile.Read(ref pictures) >= 40 + (seed % 7)), "owners made progress before shutdown");
        x.Scheduler.Dispose();
        foreach (var o in owners)
        {
            Assert.True(o.Join(SchedulerLedger.Patience));
        }

        Assert.True(churn.Join(SchedulerLedger.Patience));
        Assert.True(errors.IsEmpty, string.Join(Environment.NewLine, errors.Take(3)));
        Assert.Equal(1, refusedAfterStop);
        Assert.Equal(800, pictures);
        Assert.True(x.Scheduler.EventsDisposed);
        x.Finish();
    }

    /// <summary>
    /// 10⁴ publish/dispose races (design §18 3b gate): each iteration creates a three-helper scheduler with two owners that
    /// publish, code and complete pictures and then deregister, while the scheduler is disposed after a varying amount of
    /// progress. Publication wakes, deregistration wakes and the last owner's deferred event disposal race Dispose. No
    /// ObjectDisposedException or any other exception may escape, every helper must join, and the park events must be
    /// disposed once both owners left.
    /// </summary>
    [Fact(Explicit = true)]
    public void PublishDisposeRaces_NoObjectDisposedException()
    {
        const int Iterations = 10_000;
        var started = Stopwatch.GetTimestamp();
        var servedBeforeStop = 0L;
        var disposedAtDispose = 0;
        for (var i = 0; i < Iterations; i++)
        {
            var ledger = new SchedulerLedger();
            var scheduler = new H264WavefrontScheduler(2, 3, 64, 0, 4);
            var owners = new[] { new TestOwner(scheduler, ledger, cap: 2, new FakeSchedulerJob(ledger, unitTicks: Ticks(2))).Register(), new TestOwner(scheduler, ledger, cap: 2, new FakeSchedulerJob(ledger, unitTicks: Ticks(2))).Register() };
            var completed = 0;
            using var go = new Barrier(3);
            var failures = new ConcurrentQueue<Exception>();
            var threads = owners.Select((owner, k) => new Thread(() =>
            {
                try
                {
                    go.SignalAndWait(TestContext.Current.CancellationToken);
                    for (var p = 0; p < (k == 0 ? 4 + (i % 8) : 1 + (i % 3)); p++)
                    {
                        owner.Publish(rows: 48);
                        owner.Complete(code: true);
                        if (k == 0)
                        {
                            Interlocked.Increment(ref completed);
                        }
                    }

                    owner.Deregister();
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

            go.SignalAndWait(TestContext.Current.CancellationToken);
            var progress = i % 4;
            var spin = default(SpinWait);
            while (Volatile.Read(ref completed) < progress)
            {
                spin.SpinOnce(-1);
            }

            scheduler.Dispose();
            disposedAtDispose += scheduler.EventsDisposed ? 1 : 0;
            foreach (var t in threads)
            {
                Assert.True(t.Join(SchedulerLedger.Patience));
            }

            Assert.True(failures.IsEmpty, $"iteration {i}: {failures.FirstOrDefault()}");
            servedBeforeStop += owners.Sum(o => o.Job.HelperRows);
            Assert.True(scheduler.Joined);
            Assert.Equal(0, scheduler.LiveHelperThreads);
            Assert.True(scheduler.EventsDisposed);
            Assert.True(ledger.Violations == 0, ledger.First);
        }

        Report($"publish/dispose races {Configuration}: {Iterations} iterations, 0 exceptions, every helper joined, events disposed in every iteration ({disposedAtDispose} by Dispose, {Iterations - disposedAtDispose} by the last DeregisterOwner), {servedBeforeStop} helper rows before stop, {Stopwatch.GetElapsedTime(started).TotalSeconds:F1} s");
    }

    // ---------------------------------------------------------------- support

    /// <summary>Writes a result to the test output and, if <c>RTSP_WAVEFRONT_SCHEDULER_EVIDENCE</c> names a file, appends it there.</summary>
    /// <param name="line">The result.</param>
    internal static void Report(string line)
    {
        line = string.Create(CultureInfo.InvariantCulture, $"{line}");
        TestContext.Current.TestOutputHelper?.WriteLine(line);
        if (Environment.GetEnvironmentVariable("RTSP_WAVEFRONT_SCHEDULER_EVIDENCE") is { Length: > 0 } path)
        {
            lock (EvidenceGate)
            {
                File.AppendAllText(path, line + Environment.NewLine);
            }
        }
    }

    /// <summary>Converts microseconds to Stopwatch ticks.</summary>
    /// <param name="microseconds">The microseconds.</param>
    /// <returns>The ticks.</returns>
    internal static long Ticks(double microseconds) => (long)(microseconds * Stopwatch.Frequency / 1_000_000);

    /// <summary>Runs an owner section (register and deregister an owner), which absorbs all pending mail.</summary>
    private static void AbsorbNow(Scope x)
    {
        Assert.True(x.Scheduler.RegisterOwner());
        Assert.True(x.Scheduler.DeregisterOwner());
    }

    /// <summary>One test's scheduler, probe, ledger and fake jobs.</summary>
    private sealed class Scope
    {
        /// <summary>Every job created.</summary>
        private readonly ConcurrentQueue<FakeSchedulerJob> _jobs = new();

        /// <summary>The test's in-lock hook.</summary>
        private Action<int>? _afterAbsorb;

        /// <summary>Initializes a new instance of the <see cref="Scope"/> class.</summary>
        public Scope(int slots, int helpers, int processors = 64, int quantum = 4, TimeSpan? joinTimeout = null)
        {
            Scheduler = new H264WavefrontScheduler(slots, helpers, processors, 0, quantum, Probe, joinTimeout, h => Volatile.Read(ref _afterAbsorb)?.Invoke(h));
        }

        /// <summary>Gets the ledger.</summary>
        public SchedulerLedger Ledger { get; } = new();

        /// <summary>Gets the probe.</summary>
        public ScriptedProbe Probe { get; } = new();

        /// <summary>Gets the scheduler.</summary>
        public H264WavefrontScheduler Scheduler { get; }

        /// <summary>Sets an action run inside the lock after each helper section's absorption.</summary>
        public Action<int>? AfterAbsorb
        {
            set => Volatile.Write(ref _afterAbsorb, value);
        }

        /// <summary>Creates an owner with a new job.</summary>
        public TestOwner Owner(int cap, long unitTicks = 0)
        {
            var job = new FakeSchedulerJob(Ledger, rowWidth: 4, unitTicks: unitTicks);
            _jobs.Enqueue(job);
            return new TestOwner(Scheduler, Ledger, cap, job);
        }

        /// <summary>Checks the allocator invariants under the lock.</summary>
        public void Check() => Assert.Null(Scheduler.Inspect(a => SchedulerChecks.Check(a, Ledger)));

        /// <summary>Waits until no helper holds a budget unit.</summary>
        public void WaitIdle() => Assert.True(SchedulerLedger.WaitUntil(() => Scheduler.Inspect(static a => a.Busy == 0)), "every helper released its grant");

        /// <summary>Returns the macroblocks charged to a slot's live incarnation.</summary>
        public long Charged(int slot) => Scheduler.Inspect(a => a.GetSlot(slot).Charged);

        /// <summary>Disposes the scheduler and checks threads, leaks, violations and the accounting ledger.</summary>
        public void Finish()
        {
            Scheduler.Dispose();
            Assert.True(Scheduler.Joined, "every helper thread joined");
            Assert.Equal(0, Scheduler.LiveHelperThreads);
            Assert.True(Ledger.Violations == 0, Ledger.First);
            Assert.Null(Scheduler.Inspect(a => SchedulerChecks.Check(a, Ledger)));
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
            var helperMacroblocks = _jobs.Sum(j => j.HelperMacroblocks);
            Assert.Equal(helperMacroblocks, live + Scheduler.EndedCharged() + discarded + Scheduler.DiscardedPendingMacroblocks);
            foreach (var job in _jobs)
            {
                Assert.Equal(0, job.Attached);
                Assert.Equal(0, job.RefusedCap);
            }
        }
    }
}
