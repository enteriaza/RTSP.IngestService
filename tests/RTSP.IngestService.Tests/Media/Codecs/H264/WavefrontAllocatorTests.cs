// The deterministic scenarios D1–D28 of the Stage 3 design (§6.11) for the shared wavefront helper pool's allocator.
// Every scenario drives WavefrontAllocator through AllocatorHarness, which checks invariants I1–I9, the exact charge of
// every call and (where enabled) the service ledger, the G4 event bound and the rejection of injected stale calls after
// every allocator call. No threads, clocks or randomness without a fixed seed are involved.

using System.Diagnostics;
using System.Globalization;
using RTSP.IngestService.Media.Codecs.Video.H264.Encoder;

namespace RTSP.IngestService.Tests.Media.Codecs.H264;

/// <summary>Deterministic state-machine tests of the wavefront helper allocator.</summary>
public sealed class WavefrontAllocatorTests
{
    /// <summary>The random-walk seeds; recorded so any failure reproduces.</summary>
    private static readonly int[] Seeds = [1, 7, 42, 1009, 65537];

    /// <summary>Gets the random-walk seeds.</summary>
    public static TheoryData<int> SeedData => [.. Seeds];

    /// <summary>Gets the helper states retirement is tested in.</summary>
    public static TheoryData<string> RetireCases => ["Parked", "GrantedWhileParked", "AssignedNotAttached", "AssignedAttached", "MigratingAttached", "MigratingDetached"];

    /// <summary>Gets the waiting-slot counts ahead for the G4 scenario.</summary>
    public static TheoryData<int> AheadCounts => [0, 1, 3, 6];

    // ---------------------------------------------------------------- D1, D2: exploration

    /// <summary>
    /// D1: every interleaving of owner, helper, budget and shutdown actions to a bounded depth from two roots (empty, and
    /// three published slots with four granted helpers), 3 slots with caps {1, 2, 3} and 4 helpers, with stale and
    /// out-of-order calls injected before every helper call. States equal up to monotone counters are merged. The
    /// depths keep each run to seconds; <see cref="D01_DeepExhaustiveExploration"/> runs the deeper bounds explicitly.
    /// </summary>
    /// <param name="root">0: empty; 1: three published slots, helpers granted.</param>
    /// <param name="faults">Whether aborts and retirements are included.</param>
    /// <param name="depth">The depth bound.</param>
    [Theory]
    [InlineData(0, false, 10)]
    [InlineData(1, false, 7)]
    [InlineData(1, true, 6)]
    public void D01_ExhaustiveSmallStateExploration(int root, bool faults, int depth) => Explore(root, faults, depth);

    /// <summary>D1 at the design's depth 14 from the empty root, and at the deepest tractable bounds from the published root (explicit; minutes each).</summary>
    /// <param name="root">0: empty; 1: three published slots, helpers granted.</param>
    /// <param name="faults">Whether aborts and retirements are included.</param>
    /// <param name="depth">The depth bound.</param>
    [Theory(Explicit = true)]
    [InlineData(0, false, 14)]
    [InlineData(1, false, 10)]
    [InlineData(1, true, 8)]
    public void D01_DeepExhaustiveExploration(int root, bool faults, int depth) => Explore(root, faults, depth);

    /// <summary>Explores every interleaving from a root to a depth, merging canonically equal states.</summary>
    private static void Explore(int root, bool faults, int depth)
    {
        var start = new AllocatorHarness([1, 2, 3], helpers: 4, processors: 7, reserved: 0, quantum: 2, rowWidth: 1, maxExtraOwners: 2, trackG4: true, injectReplays: true);
        if (root == 1)
        {
            for (var s = 0; s < 3; s++)
            {
                start.Register();
            }

            for (var s = 0; s < 3; s++)
            {
                start.Publish(s);
            }

            start.Flush();
        }

        var memo = new Dictionary<UInt128, int>();
        var path = new AllocatorAction[depth];
        long transitions = 0, calls = 0, replays = 0, coalesced = 0, grantsChecked = 0;
        var watch = Stopwatch.StartNew();
        Visit(start, depth, 0);
        watch.Stop();

        Report($"D1 root={root} faults={faults} depth={depth} {Configuration}: {memo.Count} distinct canonical states, {transitions} transitions, {calls} checked allocator calls, {replays} injected stale calls rejected, {coalesced} coalesced republications absorbed, {grantsChecked} G4 grants checked (revised-G4 violations 0), {watch.Elapsed.TotalSeconds:F1} s");
        Assert.True(memo.Count > 1000, "the exploration reached a non-trivial state space");

        void Visit(AllocatorHarness state, int remaining, int level)
        {
            var key = state.CanonicalKey();
            if (memo.TryGetValue(key, out var seen) && seen >= remaining)
            {
                return;
            }

            memo[key] = remaining;
            if (remaining == 0)
            {
                return;
            }

            Span<AllocatorAction> actions = stackalloc AllocatorAction[64];
            var n = state.EnabledActions(actions, faults);
            for (var i = 0; i < n; i++)
            {
                var child = state.Clone();
                var before = child.Calls;
                var replaysBefore = child.ReplaysRejected;
                var coalescedBefore = child.CoalescedRepublications;
                var grantsBefore = child.G4!.CheckedGrants;
                path[level] = actions[i];
                try
                {
                    child.Apply(actions[i]);
                    Assert.True(child.G4.Violations == 0, child.G4.LastViolation);
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException($"D1 root={root} faults={faults} failed after: {string.Join(", ", path[..(level + 1)])}", ex);
                }

                transitions++;
                calls += child.Calls - before;
                replays += child.ReplaysRejected - replaysBefore;
                coalesced += child.CoalescedRepublications - coalescedBefore;
                grantsChecked += child.G4.CheckedGrants - grantsBefore;
                Visit(child, remaining - 1, level + 1);
            }
        }
    }

    /// <summary>
    /// D2: seeded random sequences of 10⁵ steps with registration, deregistration, reuse, budget changes, aborts,
    /// retirements, shutdowns and injected replays; every invariant, the ledger and the G4 bound are checked at every
    /// step, and the run replays identically from its seed.
    /// </summary>
    /// <param name="seed">The seed.</param>
    [Theory]
    [MemberData(nameof(SeedData))]
    public void D02_SeededRandomSequences(int seed)
    {
        var first = RandomWalk(seed, RandomSteps);
        var second = RandomWalk(seed, RandomSteps);
        Assert.Equal(first.TraceHash, second.TraceHash);
        Assert.Equal(first.Calls, second.Calls);
        Report($"D2 seed={seed} {Configuration}: {RandomSteps} steps, {first.Episodes} episodes, {first.Calls} checked allocator calls, {first.Replays} injected stale calls rejected, {first.Commits} commits, {first.Aborts} aborted commits, {first.Retires} retirements, {first.Shutdowns} shutdowns, {first.CoalescedRetries} coalesced republications; G4 grants checked {first.G4Checked}, counted older tickets consumed {first.G4Consumed}, revised-bound violations {first.G4Revised}, entries ahead {first.G4EntryAhead}, skipped decisions {first.G4Skipped}, original-wording exceedances {first.G4Original} (diagnostic), uncounted decisions {first.G4Uncertain}; trace hash {first.TraceHash:X32} (replayed identically)");
        if (first.ViolationTrace is not null)
        {
            Report($"D2 seed={seed} first revised-G4 violation: {first.ViolationTrace}");
        }

        Assert.Equal(0, first.G4Revised);
        Assert.Equal(0, first.G4EntryAhead);
        Assert.Equal(0, first.G4Skipped);
        Assert.True(first.CoalescedRetries > 0, "the walk exercised coalesced republications");
        Assert.True(first.Commits > 0 && first.Aborts > 0 && first.Retires > 0 && first.Shutdowns > 0, "the walk exercised moves, aborted moves, retirements and shutdowns");
    }

    // ---------------------------------------------------------------- D3–D14: ordering and fairness

    /// <summary>D3: with A waiting slots ahead, a slot is granted exactly at the (A+1)-th qualifying decision (G4).</summary>
    /// <param name="ahead">The waiting slots ahead.</param>
    [Theory]
    [MemberData(nameof(AheadCounts))]
    public void D03_FifoGrantAtExactDecision(int ahead)
    {
        var slots = ahead + 1;
        var x = Create(Enumerable.Repeat(1, slots).ToArray(), helpers: slots, processors: 2 * slots);
        RegisterAll(x, slots);
        for (var i = 0; i < slots; i++)
        {
            x.OwnerUp();
        }

        Assert.Equal(0, x.Allocator.Budget);
        for (var s = 0; s < slots; s++)
        {
            x.Publish(s);
            x.Flush();
        }

        var t = ahead;
        for (var k = 0; k < slots; k++)
        {
            x.OwnerDown();
            var instruction = x.Wake(k);
            Assert.Equal(WavefrontInstructionKind.Attach, instruction.Kind);
            Assert.Equal(k, instruction.Slot);
            Assert.Equal(k < ahead, x.Allocator.GetSlot(t).Ticket != 0);
        }

        Assert.Equal(slots, x.G4!.CheckedGrants);
        Assert.Equal(ahead, x.G4.MaxDecisionsWaited);
        Assert.Equal(0, x.G4.OriginalWordingExceedances);
        Assert.Equal(0, x.G4.Violations);
    }

    /// <summary>D4: a waiting slot that unpublishes before its turn and republishes keeps its place (carried ticket).</summary>
    [Fact]
    public void D04_CarriedTicketKeepsPosition()
    {
        var x = Create([1, 1, 1], helpers: 3, processors: 6);
        RegisterAll(x, 3);
        for (var i = 0; i < 3; i++)
        {
            x.OwnerUp();
        }

        for (var s = 0; s < 3; s++)
        {
            x.Publish(s);
            x.Flush();
        }

        var ticket = x.Allocator.GetSlot(1).Ticket;
        x.Complete(1);
        x.Flush();
        Assert.Equal(0, x.Allocator.GetSlot(1).Ticket);
        Assert.Equal(ticket, x.Allocator.GetSlot(1).CarriedTicket);
        x.Publish(1);
        x.Flush();
        Assert.Equal(ticket, x.Allocator.GetSlot(1).Ticket);
        Assert.Equal(0, x.Allocator.GetSlot(1).CarriedTicket);

        for (var k = 0; k < 3; k++)
        {
            x.OwnerDown();
            Assert.Equal(k, x.Wake(k).Slot);
        }

        Assert.Equal(0, x.G4!.OriginalWordingExceedances);
        Assert.Equal(0, x.G4.Violations);
    }

    /// <summary>
    /// D4: a slot that carries an older ticket while unpublished re-enters ahead of a slot that started waiting after it
    /// unpublished. The revised G4 counts the carried ticket (A = 1) and holds; the bound as originally worded in §6.6,
    /// which counts only slots waiting at that moment (A = 0), is exceeded by one decision.
    /// </summary>
    [Fact]
    public void D04_CarriedOlderTicketCountsInRevisedBound()
    {
        var x = Create([1, 1], helpers: 2, processors: 4);
        RegisterAll(x, 2);
        x.OwnerUp();
        x.OwnerUp();
        x.Publish(0);
        x.Flush();
        x.Complete(0);
        x.Flush();
        x.Publish(1);
        x.Flush();
        x.Publish(0);
        x.Flush();
        Assert.True(x.Allocator.GetSlot(0).Ticket < x.Allocator.GetSlot(1).Ticket);

        x.OwnerDown();
        Assert.Equal(0, x.Wake(0).Slot);
        x.OwnerDown();
        Assert.Equal(1, x.Wake(1).Slot);
        Assert.Equal(1, x.G4!.OriginalWordingExceedances);
        Assert.Equal(0, x.G4.Violations);
        Assert.Equal(1, x.G4.MaxDecisionsWaited);
    }

    /// <summary>D5: two helpers' boundaries applied in both orders keep I1; only the identity of the helper that moves differs.</summary>
    [Fact]
    public void D05_ConcurrentBoundariesInBothOrders()
    {
        var x = Create([3, 1], helpers: 2, processors: 4);
        RegisterAll(x, 2);
        x.Publish(0);
        x.Flush();
        Activate(x, 0);
        Activate(x, 1);
        x.Publish(1);
        x.Flush();
        Assert.Equal(0, x.Allocator.GetSlot(1).Occupancy);

        var forward = x.Clone();
        var reverse = x.Clone();
        var f0 = forward.Boundary(0);
        var f1 = forward.Boundary(1);
        var r1 = reverse.Boundary(1);
        var r0 = reverse.Boundary(0);

        Assert.Equal(WavefrontInstructionKind.DetachThenCommit, f0.Kind);
        Assert.Equal(WavefrontInstructionKind.Stay, f1.Kind);
        Assert.Equal(WavefrontInstructionKind.DetachThenCommit, r1.Kind);
        Assert.Equal(WavefrontInstructionKind.Stay, r0.Kind);
        for (var s = 0; s < 2; s++)
        {
            Assert.Equal(forward.Allocator.GetSlot(s), reverse.Allocator.GetSlot(s));
        }

        Assert.Equal(forward.Allocator.GetHelper(0).Status, reverse.Allocator.GetHelper(1).Status);
        Assert.Equal(forward.Allocator.GetHelper(1).Status, reverse.Allocator.GetHelper(0).Status);
    }

    /// <summary>D6: a publication written after the last absorption is absorbed at the next transition (G5) and served (G4).</summary>
    [Fact]
    public void D06_PublicationAbsorbedAtNextTransition()
    {
        var x = Create([2], helpers: 1, processors: 2);
        RegisterAll(x, 1);
        Assert.Equal(WavefrontInstructionKind.Park, x.Wake(0).Kind);
        x.Publish(0);
        Assert.False(x.Allocator.GetSlot(0).Published);
        var instruction = x.Wake(0);
        Assert.True(x.Allocator.GetSlot(0).Published);
        Assert.Equal(WavefrontInstructionKind.Attach, instruction.Kind);
        Assert.Equal(0, instruction.Slot);
        Assert.Equal(x.JobGeneration(0), instruction.Generation);
    }

    /// <summary>D7: eight published slots, three helpers, Q = 4, round-robin unit completions: every slot is served within the G4 bound and helpers rotate.</summary>
    [Fact]
    public void D07_RotationWithMoreSessionsThanHelpers()
    {
        var x = Create([2, 2, 2, 2, 2, 2, 2, 2], helpers: 3, processors: 11);
        RegisterAll(x, 8);
        PublishAll(x, 8);
        var grants = new int[8];
        var commits = 0;
        for (var step = 0; step < 3000; step++)
        {
            commits += Step(x, step % 3, grants);
        }

        Assert.All(grants, g => Assert.True(g >= 10, $"a slot was granted only {g} times"));
        Assert.True(commits > 100, "helpers rotated");
        Assert.True(x.G4!.CheckedGrants > 100);
        Assert.Equal(0, x.G4.OriginalWordingExceedances);
        Assert.Equal(0, x.G4.RevisedViolations);
        Assert.True(x.G4.MaxDecisionsWaited <= 7);
        Report($"D7: grants per slot [{string.Join(", ", grants)}], {commits} commits, G4 grants checked {x.G4.CheckedGrants}, max decisions waited {x.G4.MaxDecisionsWaited}");
    }

    /// <summary>D8: a descheduled helper that never reports again does not stop the others; G4 holds for their decisions.</summary>
    [Fact]
    public void D08_DescheduledHelper()
    {
        var x = Create([2, 2, 2, 2, 2], helpers: 3, processors: 8);
        RegisterAll(x, 5);
        PublishAll(x, 5);
        Activate(x, 1);
        var stuck = x.AttachedSlot(1);
        var grants = new int[5];
        for (var step = 0; step < 2000; step++)
        {
            Step(x, step % 2 == 0 ? 0 : 2, grants);
        }

        Assert.Equal(HelperPhase.Working, x.Phase(1));
        Assert.Equal(stuck, x.AttachedSlot(1));
        for (var s = 0; s < 5; s++)
        {
            Assert.True(s == stuck || grants[s] >= 10, $"slot {s} was granted only {grants[s]} times");
        }

        Assert.Equal(0, x.G4!.OriginalWordingExceedances);
        Assert.Equal(0, x.G4.RevisedViolations);
    }

    /// <summary>D9: a budget decrease from 6 to 2 makes no new grants; the excess drains only at boundaries, from maximally occupied slots first.</summary>
    [Fact]
    public void D09_BudgetDecreaseDrainsFromMaximallyOccupiedSlots()
    {
        var x = Create([3, 2, 1], helpers: 6, processors: 9);
        RegisterAll(x, 3);
        PublishAll(x, 3);
        for (var h = 0; h < 6; h++)
        {
            Activate(x, h);
        }

        Assert.Equal((3, 2, 1), (x.Allocator.GetSlot(0).Occupancy, x.Allocator.GetSlot(1).Occupancy, x.Allocator.GetSlot(2).Occupancy));
        for (var i = 0; i < 4; i++)
        {
            x.OwnerUp();
        }

        Assert.Equal(2, x.Allocator.Budget);
        Assert.Equal(6, x.Allocator.Busy);
        var seq = x.Allocator.GrantSeq;
        var recalls = 0;
        for (var round = 0; round < 20 && x.Allocator.Busy > x.Allocator.Budget; round++)
        {
            for (var h = 0; h < 6 && x.Allocator.Busy > x.Allocator.Budget; h++)
            {
                if (x.Phase(h) != HelperPhase.Working)
                {
                    continue;
                }

                var slot = x.AttachedSlot(h);
                var occupancy = x.Allocator.GetSlot(slot).Occupancy;
                var max = Enumerable.Range(0, 3).Max(s => x.Allocator.GetSlot(s).Occupancy);
                var busy = x.Allocator.Busy;
                var instruction = x.Boundary(h);
                if (busy > x.Allocator.Budget && occupancy == max)
                {
                    Assert.Equal(WavefrontInstructionKind.DetachThenReport, instruction.Kind);
                    x.Detach(h);
                    Assert.Equal(WavefrontInstructionKind.Park, x.Report(h).Kind);
                    Assert.Equal(busy - 1, x.Allocator.Busy);
                    recalls++;
                }
                else
                {
                    Assert.Equal(WavefrontInstructionKind.Stay, instruction.Kind);
                }
            }
        }

        Assert.Equal(4, recalls);
        Assert.Equal(2, x.Allocator.Busy);
        Assert.Equal(seq, x.Allocator.GrantSeq);
        for (var h = 0; h < 6; h++)
        {
            if (x.Phase(h) == HelperPhase.Working)
            {
                Assert.NotEqual(WavefrontInstructionKind.DetachThenReport, x.Boundary(h).Kind);
            }
        }
    }

    /// <summary>D10: a stale grant on a deregistered and reused slot: its release decrements nothing on the new incarnation; busy drops once, at its own transition.</summary>
    [Fact]
    public void D10_StaleGrantAfterSlotReuse()
    {
        var x = Create([1], helpers: 2, processors: 3);
        RegisterAll(x, 1);
        x.Publish(0);
        x.Flush();
        Assert.Equal(WavefrontHelperStatus.Assigned, x.Allocator.GetHelper(0).Status);
        var stale = x.Allocator.GetHelper(0).SourceVersion;
        x.Complete(0);
        x.Deregister(0);
        Assert.Equal(0, x.Register());
        x.Publish(0);
        x.Flush();
        Assert.Equal(2, x.Allocator.Busy);
        Assert.Equal(WavefrontInstructionKind.Attach, x.Wake(1).Kind);
        Assert.True(x.Attach(1));
        Assert.Equal(2, x.Allocator.Busy);
        Assert.Equal(1, x.Allocator.GetSlot(0).Granted);

        var wake = x.Wake(0);
        Assert.Equal(stale, wake.Version);
        Assert.False(x.Attach(0));
        Assert.Equal(HelperPhase.Idle, x.Phase(0));
        Assert.Equal(1, x.Allocator.Busy);
        Assert.Equal(1, x.Allocator.GetSlot(0).Granted);
    }

    /// <summary>D10: rows reported for a deregistered and reused slot are discarded, never charged to the new incarnation.</summary>
    [Fact]
    public void D10_StaleChargeAfterSlotReuse()
    {
        var x = Create([1], helpers: 1, processors: 2, rowWidth: 5);
        RegisterAll(x, 1);
        x.Publish(0);
        x.Flush();
        Activate(x, 0);
        x.Unit(0);
        x.Unit(0);
        x.Abort(0);
        x.Complete(0);
        x.Deregister(0);
        Assert.Equal(0, x.Register());
        x.Publish(0);
        x.Flush();
        var service = x.Allocator.GetSlot(0).Service;
        Assert.Equal(1, x.Allocator.Busy);
        x.Report(0);
        Assert.Equal(10, x.Allocator.DiscardedCharge);
        Assert.Equal(0, x.Allocator.GetSlot(0).Charged);
        Assert.Equal(service, x.Allocator.GetSlot(0).Service);
    }

    /// <summary>D11: shutdown with parked, assigned (attached and not) and migrating helpers: no grant or commit afterwards; all exit; busy and counters end at 0.</summary>
    [Fact]
    public void D11_ShutdownWithEveryHelperState()
    {
        var x = Create([3, 1, 1], helpers: 4, processors: 5);
        RegisterAll(x, 2);
        x.Publish(0);
        x.Flush();
        Assert.Equal(WavefrontInstructionKind.Park, x.Wake(3).Kind);
        Activate(x, 0);
        Activate(x, 1);
        Assert.Equal(WavefrontInstructionKind.Attach, x.Wake(2).Kind);
        x.Publish(1);
        x.Flush();
        Assert.Equal(WavefrontInstructionKind.DetachThenCommit, x.Boundary(1).Kind);

        x.Shutdown();
        Assert.Equal(0, x.Allocator.Budget);
        Assert.Equal(-1, x.Register());
        Assert.False(x.OwnerUp());
        Assert.Equal(WavefrontInstructionKind.Exit, x.Wake(3).Kind);
        Assert.True(x.Attach(2));
        Assert.Equal(WavefrontInstructionKind.DetachThenReport, x.Boundary(2).Kind);
        x.Detach(2);
        Assert.Equal(WavefrontInstructionKind.Exit, x.Report(2).Kind);
        Assert.Equal(WavefrontInstructionKind.DetachThenReport, x.Boundary(0).Kind);
        x.Detach(0);
        Assert.Equal(WavefrontInstructionKind.Exit, x.Report(0).Kind);
        x.Detach(1);
        Assert.Equal(WavefrontInstructionKind.Exit, x.Commit(1).Kind);

        Assert.Equal(0, x.Allocator.Busy);
        for (var s = 0; s < 2; s++)
        {
            Assert.Equal(0, x.Allocator.GetSlot(s).Occupancy);
            x.Complete(s);
            x.Deregister(s);
        }

        Assert.Equal(0, x.Allocator.ActiveOwners);
        Assert.Equal(0, x.Allocator.Budget);
    }

    /// <summary>
    /// D12: a retry republish of the same incarnation (its picture completes and the next generation is published) keeps
    /// its outstanding ticket and service whether the unpublish is absorbed on its own (case A) or coalesced with the
    /// republish into one absorbed word (case B). No ticket is issued, the slot keeps its place between an older and a
    /// newer waiting slot, and every later grant and attach names the new generation.
    /// </summary>
    /// <param name="coalesced">Case B: the unpublish and the republish are absorbed together.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void D12_RetryRepublishKeepsTicketAndService(bool coalesced) => RetryRepublish(coalesced);

    /// <summary>D12: cases A and B leave the allocator in exactly the same state.</summary>
    [Fact]
    public void D12_SeparateAndCoalescedRetryReachTheSameState()
    {
        var separate = WaitingSlots(3, published: 3);
        var coalesced = separate.Clone();
        Retry(separate, 1, coalesced: false);
        Retry(coalesced, 1, coalesced: true);
        Assert.Equal(separate.Fingerprint(), coalesced.Fingerprint());
    }

    /// <summary>
    /// D12: a retry whose ticket was already consumed (a helper was granted the previous picture) does not resurrect it:
    /// the attach issued for the previous picture is refused, its release gives the slot a new tail ticket, and the slot
    /// is served after the slots already waiting.
    /// </summary>
    /// <param name="coalesced">Whether the unpublish and the republish are absorbed together.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void D12_RetryAfterTicketConsumedGetsTailTicket(bool coalesced) => RetryAfterConsumed(coalesced);

    /// <summary>D12: a helper granted while parked and woken after a retry republish attaches to the new generation; the grant belongs to the incarnation.</summary>
    /// <param name="coalesced">Whether the unpublish and the republish are absorbed together.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void D12_HelperGrantedWhileParkedAttachesToRetryGeneration(bool coalesced) => GrantedWhileParkedRetry(coalesced);

    /// <summary>D12: mail naming another incarnation of the slot is ignored; only the live incarnation's words are absorbed.</summary>
    [Fact]
    public void D12_MailFromAnotherIncarnationIsIgnored()
    {
        var a = new WavefrontAllocator(1, 1, 1, 0, 4);
        Assert.True(a.RegisterOwner());
        var first = a.RegisterSlot(1);
        Assert.True(a.DeregisterSlot(first.Slot, first.Version));
        var second = a.RegisterSlot(1);
        Assert.Equal(first.Slot, second.Slot);
        a.Absorb([new WavefrontSlotMail(first.Slot, first.Version, 7, true)]);
        Assert.False(a.GetSlot(second.Slot).Published);
        Assert.Equal(0, a.NextTicket);
        a.Absorb([new WavefrontSlotMail(second.Slot, second.Version, 1, true)]);
        Assert.True(a.GetSlot(second.Slot).Published);
        Assert.Equal(1, a.GetSlot(second.Slot).Ticket);
    }

    /// <summary>D13: a slot idle for many transitions republishes at the minimum published service (start-time rule).</summary>
    [Fact]
    public void D13_StartTimeRule()
    {
        var x = Create([1, 1, 1], helpers: 2, processors: 5, rowWidth: 2);
        RegisterAll(x, 3);
        x.Publish(0);
        x.Publish(1);
        x.Flush();
        Activate(x, 0);
        Activate(x, 1);
        var a = x.AttachedSlot(0);
        var b = x.AttachedSlot(1);
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(WavefrontInstructionKind.Stay, x.Boundary(0).Kind);
            if (i < 6)
            {
                Assert.Equal(WavefrontInstructionKind.Stay, x.Boundary(1).Kind);
            }
        }

        Assert.Equal(0, x.Allocator.GetSlot(2).Service);
        x.Publish(2);
        x.Flush();
        Assert.Equal(Math.Min(x.Allocator.GetSlot(a).Service, x.Allocator.GetSlot(b).Service), x.Allocator.GetSlot(2).Service);
        Assert.Equal(12, x.Allocator.GetSlot(2).Service);
    }

    /// <summary>D14: one slot at its cap while others wait: no grant beyond the cap; waiting slots are served first.</summary>
    [Fact]
    public void D14_FullCapWithOthersWaiting()
    {
        var x = Create([1, 2], helpers: 3, processors: 5);
        RegisterAll(x, 2);
        x.Publish(0);
        x.Flush();
        Assert.Equal(1, x.Allocator.GetSlot(0).Occupancy);
        Assert.Equal(WavefrontInstructionKind.Park, x.Wake(1).Kind);
        x.Publish(1);
        x.Flush();
        Assert.Equal(1, x.Allocator.GetSlot(0).Occupancy);
        Assert.Equal(2, x.Allocator.GetSlot(1).Occupancy);
        Assert.Equal(1, x.Allocator.GetHelper(1).SourceSlot);
        Assert.Equal(1, x.Allocator.GetHelper(2).SourceSlot);
    }

    // ---------------------------------------------------------------- D15–D24: two-phase migration

    /// <summary>D15: a pending move's reservation fills a cap-1 destination; another helper's selection cannot take it; BeginMove leaves busy unchanged.</summary>
    [Fact]
    public void D15_ReservationVisibleToOtherDecisions()
    {
        var x = MoveSetup(helpers: 3, extraOwners: 1);
        var busy = x.Allocator.Busy;
        Assert.Equal(WavefrontInstructionKind.DetachThenCommit, x.Boundary(0).Kind);
        Assert.Equal(busy, x.Allocator.Busy);
        Assert.Equal(1, x.Allocator.GetSlot(1).Incoming);
        Assert.Equal(1, x.Allocator.GetSlot(1).Occupancy);
        x.OwnerDown();
        var instruction = x.Wake(2);
        Assert.Equal(WavefrontInstructionKind.Attach, instruction.Kind);
        Assert.Equal(0, instruction.Slot);
        Assert.Equal(1, x.Allocator.GetSlot(1).Occupancy);
    }

    /// <summary>D16: a successful move releases the source once, in CommitMove, converts the reservation without changing occupancy, and attaches to the destination's current generation.</summary>
    [Fact]
    public void D16_SuccessfulTwoPhaseMove()
    {
        var x = MoveSetup(helpers: 2, extraOwners: 0);
        Assert.Equal(WavefrontInstructionKind.DetachThenCommit, x.Boundary(0).Kind);
        Assert.Equal(2, x.Allocator.GetSlot(0).Granted);
        x.Detach(0);
        Assert.Equal(2, x.Allocator.GetSlot(0).Granted);
        var instruction = x.Commit(0);
        Assert.Equal(WavefrontInstructionKind.Attach, instruction.Kind);
        Assert.Equal(1, instruction.Slot);
        Assert.Equal(x.JobGeneration(1), instruction.Generation);
        Assert.Equal(1, x.Allocator.GetSlot(0).Granted);
        Assert.Equal((1, 0, 1), (x.Allocator.GetSlot(1).Granted, x.Allocator.GetSlot(1).Incoming, x.Allocator.GetSlot(1).Occupancy));
        Assert.Equal(2, x.Allocator.Busy);
        Assert.True(x.Attach(0));
    }

    /// <summary>D17: the destination unpublishes between the phases: the commit aborts, releasing the reservation and the budget unit once, then selects afresh.</summary>
    [Fact]
    public void D17_DestinationUnpublishedBetweenPhases()
    {
        var x = MoveSetup(helpers: 2, extraOwners: 0);
        x.Boundary(0);
        x.Complete(1);
        x.Detach(0);
        var busy = x.Allocator.Busy;
        var instruction = x.Commit(0);
        AssertAborted(x, 1, busy, instruction);
        Assert.False(x.Allocator.GetSlot(1).Published);
    }

    /// <summary>D18: the destination is deregistered and reused between the phases: no decrement on the new incarnation; busy released once.</summary>
    [Fact]
    public void D18_DestinationReusedBetweenPhases()
    {
        var x = MoveSetup(helpers: 2, extraOwners: 0);
        x.Boundary(0);
        var reserved = x.Allocator.GetHelper(0).DestinationVersion;
        x.Complete(1);
        x.Deregister(1);
        Assert.Equal(1, x.Register());
        x.Publish(1);
        x.Flush();
        Assert.NotEqual(reserved, x.Allocator.GetSlot(1).Version);
        Assert.Equal(0, x.Allocator.GetSlot(1).Incoming);
        x.Detach(0);
        var busy = x.Allocator.Busy;
        var instruction = x.Commit(0);
        AssertAborted(x, 1, busy, instruction);
        Assert.Equal(0, x.Allocator.GetSlot(1).Incoming);
    }

    /// <summary>D19: the destination publishes a new generation between the phases: the commit succeeds and names the new generation.</summary>
    /// <param name="coalesced">Whether the unpublish and the publish are absorbed together.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void D19_DestinationNewGenerationBetweenPhases(bool coalesced)
    {
        var x = MoveSetup(helpers: 2, extraOwners: 0);
        x.Boundary(0);
        var old = x.JobGeneration(1);
        x.Complete(1);
        if (!coalesced)
        {
            x.Flush();
        }

        x.Publish(1);
        x.Detach(0);
        var instruction = x.Commit(0);
        Assert.Equal(WavefrontInstructionKind.Attach, instruction.Kind);
        Assert.Equal(1, instruction.Slot);
        Assert.Equal(old + 1, instruction.Generation);
        Assert.True(x.Attach(0));
    }

    /// <summary>D20: the destination runs out of work between the phases: the commit aborts. (No transition clears eligibility of a live slot, so the "ineligible" cause cannot be produced.)</summary>
    [Fact]
    public void D20_DestinationOutOfWorkBetweenPhases()
    {
        var x = MoveSetup(helpers: 2, extraOwners: 0);
        x.Boundary(0);
        x.RunOut(1);
        x.Detach(0);
        var busy = x.Allocator.Busy;
        var instruction = x.Commit(0);
        AssertAborted(x, 1, busy, instruction);
        Assert.True(x.Allocator.GetSlot(1).Eligible);
    }

    /// <summary>D21: a budget decrease between the phases (busy > H at the commit): the commit aborts, releases the budget unit, and the helper parks.</summary>
    [Fact]
    public void D21_BudgetDecreaseBetweenPhases()
    {
        var x = MoveSetup(helpers: 2, extraOwners: 0);
        x.Boundary(0);
        x.OwnerUp();
        Assert.Equal(1, x.Allocator.Budget);
        x.Detach(0);
        var instruction = x.Commit(0);
        Assert.Equal(WavefrontInstructionKind.Park, instruction.Kind);
        Assert.Equal(1, x.Allocator.Busy);
        Assert.Equal(0, x.Allocator.GetSlot(1).Occupancy);
    }

    /// <summary>D22: the source picture completes between the phases: the source claim is released exactly once, in CommitMove, and the source gets no ticket while unpublished.</summary>
    /// <param name="flush">Whether the unpublish is absorbed before the commit's own section.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void D22_SourceCompletesBetweenPhases(bool flush)
    {
        var x = QuantumMoveSetup();
        x.Detach(0);
        x.Complete(0);
        if (flush)
        {
            x.Flush();
            Assert.Equal(1, x.Allocator.GetSlot(0).Granted);
            Assert.False(x.Allocator.GetSlot(0).Published);
        }

        var instruction = x.Commit(0);
        Assert.Equal(WavefrontInstructionKind.Attach, instruction.Kind);
        Assert.Equal(1, instruction.Slot);
        var source = x.Allocator.GetSlot(0);
        Assert.Equal(0, source.Granted);
        Assert.Equal(0, source.Ticket);
        Assert.Equal(0, source.CarriedTicket);
    }

    /// <summary>D23: the source slot is deregistered (and optionally reused) between the phases: the source release is a no-op on the new incarnation.</summary>
    /// <param name="reuse">Whether the slot is reused and published again.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void D23_SourceDeregisteredBetweenPhases(bool reuse)
    {
        var x = QuantumMoveSetup();
        x.Detach(0);
        x.Complete(0);
        x.Deregister(0);
        if (reuse)
        {
            Assert.Equal(0, x.Register());
            x.Publish(0);
            x.Flush();
        }

        var before = x.Allocator.GetSlot(0);
        var instruction = x.Commit(0);
        Assert.Equal(WavefrontInstructionKind.Attach, instruction.Kind);
        Assert.Equal(1, instruction.Slot);
        var after = x.Allocator.GetSlot(0);
        Assert.Equal(before.Version, after.Version);
        Assert.Equal(before.Granted, after.Granted);
        Assert.Equal(0, after.Granted);
        Assert.Equal(reuse, after.Ticket != 0);
    }

    /// <summary>D24: shutdown between the phases: the commit aborts with Exit and makes no grant.</summary>
    [Fact]
    public void D24_ShutdownBetweenPhases()
    {
        var x = MoveSetup(helpers: 2, extraOwners: 0);
        x.Boundary(0);
        x.Shutdown();
        x.Detach(0);
        var seq = x.Allocator.GrantSeq;
        Assert.Equal(WavefrontInstructionKind.Exit, x.Commit(0).Kind);
        Assert.Equal(seq, x.Allocator.GrantSeq);
        Assert.Equal(0, x.Allocator.GetSlot(1).Occupancy);
        Assert.Equal(1, x.Allocator.Busy);
    }

    // ---------------------------------------------------------------- D25–D28: faults, replays, accounting, urgency

    /// <summary>D25: retirement in each non-terminal status releases the source, the destination and the budget unit exactly once and discards pending service.</summary>
    /// <param name="state">The helper's state when it retires.</param>
    [Theory]
    [MemberData(nameof(RetireCases))]
    public void D25_RetirementInEachStatus(string state)
    {
        var x = MoveSetup(helpers: 3, extraOwners: 1, rowWidth: 3);
        int helper;
        switch (state)
        {
            case "Parked":
                helper = 2;
                Assert.Equal(WavefrontInstructionKind.Park, x.Wake(2).Kind);
                break;
            case "GrantedWhileParked":
                helper = 2;
                x.OwnerDown();
                x.Complete(1);
                x.Flush();
                x.Publish(1);
                x.Flush();
                Assert.Equal(WavefrontHelperStatus.Assigned, x.Allocator.GetHelper(2).Status);
                Assert.Equal(HelperPhase.Idle, x.Phase(2));
                break;
            case "AssignedNotAttached":
                helper = 2;
                x.OwnerDown();
                Assert.Equal(WavefrontInstructionKind.Attach, x.Wake(2).Kind);
                break;
            case "AssignedAttached":
                helper = 1;
                x.Unit(1);
                x.Unit(1);
                break;
            case "MigratingAttached":
                helper = 0;
                x.Unit(0);
                Assert.Equal(WavefrontInstructionKind.DetachThenCommit, x.Boundary(0).Kind);
                break;
            default:
                helper = 0;
                Assert.Equal(WavefrontInstructionKind.DetachThenCommit, x.Boundary(0).Kind);
                x.Detach(0);
                break;
        }

        var record = x.Allocator.GetHelper(helper);
        var pending = x.Pending(helper);
        var discardedBefore = record.SourceSlot < 0 ? 0 : x.Ledger(record.SourceSlot, record.SourceVersion).DiscardedRetire;
        var busy = x.Allocator.Busy;
        var running = x.Allocator.RunningHelpers;
        var slots = new[] { x.Allocator.GetSlot(0), x.Allocator.GetSlot(1) };
        x.Retire(helper);

        var holds = record.Status is WavefrontHelperStatus.Assigned or WavefrontHelperStatus.Migrating;
        Assert.Equal(busy - (holds ? 1 : 0), x.Allocator.Busy);
        Assert.Equal(running - 1, x.Allocator.RunningHelpers);
        for (var s = 0; s < 2; s++)
        {
            var after = x.Allocator.GetSlot(s);
            Assert.Equal(slots[s].Granted - (holds && record.SourceSlot == s ? 1 : 0), after.Granted);
            Assert.Equal(slots[s].Incoming - (record.Status == WavefrontHelperStatus.Migrating && record.DestinationSlot == s ? 1 : 0), after.Incoming);
            Assert.Equal(slots[s].Charged, after.Charged);
        }

        if (record.SourceSlot >= 0)
        {
            Assert.Equal(discardedBefore + pending, x.Ledger(record.SourceSlot, record.SourceVersion).DiscardedRetire);
        }

        Assert.Equal(state == "AssignedAttached" ? 6 : 0, pending);
        Assert.Equal(0, x.Allocator.DiscardedCharge);
    }

    /// <summary>D26: replayed and out-of-order calls (CommitMove twice, OnDetached after CommitMove, Reevaluate with an old token, OnAttachFailed after a successful commit) are rejected with no state change and no charge.</summary>
    [Fact]
    public void D26_ReplayedAndOutOfOrderCalls()
    {
        var x = MoveSetup(helpers: 2, extraOwners: 0);
        x.Unit(0);
        var reevaluateOp = x.Allocator.GetHelper(0).Op;
        Assert.Equal(WavefrontInstructionKind.DetachThenCommit, x.Boundary(0).Kind);
        x.Detach(0);
        var commitOp = x.Allocator.GetHelper(0).Op;
        Assert.Equal(WavefrontInstructionKind.Attach, x.Commit(0).Kind);
        Assert.True(x.Attach(0));

        var a = x.Allocator;
        var before = x.Fingerprint();
        Assert.Equal(WavefrontInstructionKind.Rejected, a.CommitMove(0, commitOp).Kind);
        Assert.Equal(WavefrontInstructionKind.Rejected, a.CommitMove(0, a.GetHelper(0).Op).Kind);
        Assert.Equal(WavefrontInstructionKind.Rejected, a.OnDetached(0, commitOp, 9).Kind);
        Assert.Equal(WavefrontInstructionKind.Rejected, a.Reevaluate(0, reevaluateOp, 9, 9, true).Kind);
        Assert.Equal(WavefrontInstructionKind.Rejected, a.OnAttachFailed(0, commitOp).Kind);
        Assert.Equal(before, x.Fingerprint());
        x.CheckInvariants();
        Assert.Equal(WavefrontInstructionKind.Stay, x.Boundary(0).Kind);
    }

    /// <summary>D27: the exact-once ledger over completed rows, reports, a migration, a failed migration, detaches, a cancellation, a retirement and a deregistration balances exactly for every incarnation.</summary>
    [Fact]
    public void D27_ExactOnceAccountingLedger()
    {
        const int W = 4;
        var x = Create([3, 2], helpers: 3, processors: 5, quantum: 2, rowWidth: W);
        RegisterAll(x, 2);
        x.Publish(0);
        x.Flush();
        for (var h = 0; h < 3; h++)
        {
            Activate(x, h);
        }

        var a0 = x.Allocator.GetSlot(0).Version;

        // Rows reported at a boundary.
        x.Unit(0);
        x.Unit(0);
        Assert.Equal(WavefrontInstructionKind.Stay, x.Boundary(0).Kind);

        // A migration: the source rows are charged before BeginMove; CommitMove charges nothing.
        x.Publish(1);
        x.Flush();
        x.Unit(1);
        Assert.Equal(WavefrontInstructionKind.DetachThenCommit, x.Boundary(1).Kind);
        x.Detach(1);
        Assert.Equal(1, x.Commit(1).Slot);
        Assert.True(x.Attach(1));
        var b0 = x.Allocator.GetSlot(1).Version;

        // Work runs out at the destination: charged at the boundary, nothing left for OnDetached.
        x.Unit(1);
        x.Unit(1);
        x.RunOut(1);
        Assert.Equal(WavefrontInstructionKind.DetachThenReport, x.Boundary(1).Kind);
        x.Detach(1);
        Assert.Equal(0, x.Report(1).Slot);
        Assert.True(x.Attach(1));

        // A failed migration: the destination runs out between the phases.
        x.Complete(1);
        x.Flush();
        x.Publish(1);
        x.Flush();
        Assert.Equal(WavefrontInstructionKind.DetachThenCommit, x.Boundary(2).Kind);
        x.RunOut(1);
        x.Detach(2);
        Assert.Equal(0, x.Commit(2).Slot);
        Assert.True(x.Attach(2));

        // A cancellation: completed rows are charged by OnDetached, the partly coded row adds nothing.
        x.Unit(0);
        x.Abort(0);
        Assert.Equal(WavefrontInstructionKind.Attach, x.Report(0).Kind);

        // A retirement discards the pending rows.
        x.Unit(1);
        x.Unit(1);
        x.Retire(1);

        // A deregistration: rows reported afterwards are discarded, never charged to the reused slot.
        x.Unit(2);
        x.Abort(2);
        x.Complete(0);
        x.Deregister(0);
        Assert.Equal(0, x.Register());
        x.Report(2);

        var a = x.Ledger(0, a0);
        var b = x.Ledger(1, b0);
        Assert.Equal(40, a.Completed);
        Assert.Equal(28, a.Charged);
        Assert.Equal(8, a.DiscardedRetire);
        Assert.Equal(4, a.DiscardedStale);
        Assert.Equal(a.Completed, a.Charged + a.DiscardedRetire + a.DiscardedStale);
        Assert.Equal(12, b.Completed);
        Assert.Equal(12, b.Charged);
        Assert.Equal(b.Charged, x.Allocator.GetSlot(1).Charged);
        Assert.Equal(b.Charged + b.Lift, x.Allocator.GetSlot(1).Service);
        Assert.Equal(4, x.Allocator.DiscardedCharge);
        Assert.Equal(0, x.Allocator.GetSlot(0).Charged);
    }

    /// <summary>D28: continuous urgency with P > H: every unit takes the lock; Reevaluate returns Stay except at the Q-th unit of a helper on an occupancy-1 slot; G4 holds.</summary>
    [Fact]
    public void D28_ContinuousUrgency()
    {
        const int Q = 4;
        var x = Create([1, 1, 1, 1, 1], helpers: 2, processors: 7, quantum: Q);
        RegisterAll(x, 5);
        PublishAll(x, 5);
        Activate(x, 0);
        Activate(x, 1);
        var calls = x.Calls;
        int units = 0, moves = 0;
        for (var step = 0; step < 4000; step++)
        {
            var h = step % 2;
            switch (x.Phase(h))
            {
                case HelperPhase.Working:
                    Assert.True(x.Allocator.Urgent);
                    var occupancy = x.Allocator.GetSlot(x.AttachedSlot(h)).Occupancy;
                    var unitsBefore = x.Units(h);
                    var instruction = x.Boundary(h);
                    units++;
                    if (occupancy == 1 && unitsBefore + 1 >= Q)
                    {
                        Assert.Equal(WavefrontInstructionKind.DetachThenCommit, instruction.Kind);
                        moves++;
                    }
                    else
                    {
                        Assert.Equal(WavefrontInstructionKind.Stay, instruction.Kind);
                    }

                    break;
                case HelperPhase.MustDetachCommit:
                    x.Detach(h);
                    break;
                case HelperPhase.DetachedCommit:
                    Assert.Equal(WavefrontInstructionKind.Attach, x.Commit(h).Kind);
                    break;
                case HelperPhase.AttachPending:
                    Assert.True(x.Attach(h));
                    break;
                default:
                    Assert.Fail($"helper {h} in {x.Phase(h)}");
                    break;
            }
        }

        var transitions = x.Calls - calls;
        Assert.Equal(0, x.G4!.OriginalWordingExceedances);
        Assert.Equal(0, x.G4.RevisedViolations);
        Assert.InRange(moves, (units / Q) - 2, units / Q);
        Report($"D28: {units} units, {moves} moves, {transitions} checked allocator calls ({(double)transitions / units:F2} per unit; each section = SetWork as needed + Absorb + the call), G4 grants checked {x.G4.CheckedGrants}, max decisions waited {x.G4.MaxDecisionsWaited}");
    }

    // ---------------------------------------------------------------- revised G4: outstanding older tickets

    /// <summary>Gets the corrective follow-up scenarios replayed for determinism.</summary>
    public static TheoryData<string> CorrectiveScenarios =>
    [
        "RetrySeparate", "RetryCoalesced", "ConsumedSeparate", "ConsumedCoalesced", "ParkedSeparate", "ParkedCoalesced",
        "OlderUnpublished", "MultipleOlder", "MigrationCommit", "MigrationAbort", "AttachRefusal", "Reuse",
    ];

    /// <summary>
    /// An older ticket temporarily unpublished when the target starts waiting stays outstanding and counts in the
    /// target's A; the target is granted first while it is away, and the older ticket, not consumed, is restored on
    /// republication and precedes the newer waiting slot.
    /// </summary>
    [Fact]
    public void G4_OlderTicketUnpublishedWhenTargetStartsWaiting() => OlderUnpublished();

    /// <summary>
    /// Several older tickets unpublish and republish independently around the target's start: each re-enters with its
    /// own ticket, the target is granted exactly at decision A + 1 with A = 3 (one waiting, two carried), and the bound
    /// as originally worded (A = 1) would be exceeded.
    /// </summary>
    [Fact]
    public void G4_MultipleOlderTicketsUnpublishAndRepublishIndependently() => MultipleOlder();

    /// <summary>
    /// A migration reservation consumes the destination's ticket exactly once: a commit converts it without a second
    /// turn, and an aborted commit does not restore it; the destination gets a new tail ticket behind the slots waiting.
    /// </summary>
    /// <param name="abort">Whether the commit aborts (budget decrease between the phases).</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void G4_MigrationReservationConsumesTicketOnce(bool abort) => Migration(abort);

    /// <summary>A refused attach (the picture ended before the granted helper attached) does not restore the consumed ticket; the next publication waits at the tail.</summary>
    [Fact]
    public void G4_AttachRefusalDoesNotRestoreTicket() => AttachRefusal();

    /// <summary>A slot deregistered while carrying a ticket and reused does not pass that ticket to the new incarnation.</summary>
    [Fact]
    public void G4_ReusedSlotDoesNotInheritOldIncarnationTicket() => Reuse();

    /// <summary>Every corrective scenario replays to the same allocator state, harness state and G4 record.</summary>
    /// <param name="scenario">The scenario.</param>
    [Theory]
    [MemberData(nameof(CorrectiveScenarios))]
    public void G4_CorrectiveScenariosReplayIdentically(string scenario)
    {
        var first = RunCorrective(scenario);
        var second = RunCorrective(scenario);
        Assert.Equal(first.Fingerprint(), second.Fingerprint());
        Assert.Equal(first.CanonicalKey(), second.CanonicalKey());
        Assert.Equal(first.Calls, second.Calls);
        Assert.Equal((first.G4!.CheckedGrants, first.G4.ConsumedAhead, first.G4.MaxDecisionsWaited, first.G4.OriginalWordingExceedances), (second.G4!.CheckedGrants, second.G4.ConsumedAhead, second.G4.MaxDecisionsWaited, second.G4.OriginalWordingExceedances));
        Assert.Equal(0, first.G4.Violations);
        Report($"corrective {scenario} {Configuration}: {first.Calls} checked calls, G4 grants checked {first.G4.CheckedGrants}, counted tickets consumed {first.G4.ConsumedAhead}, max decisions waited {first.G4.MaxDecisionsWaited}, original-wording exceedances {first.G4.OriginalWordingExceedances}, revised violations 0, final fingerprint {first.Fingerprint():X32} (replayed identically)");
    }

    /// <summary>Runs a corrective scenario by name.</summary>
    private static AllocatorHarness RunCorrective(string scenario) => scenario switch
    {
        "RetrySeparate" => RetryRepublish(coalesced: false),
        "RetryCoalesced" => RetryRepublish(coalesced: true),
        "ConsumedSeparate" => RetryAfterConsumed(coalesced: false),
        "ConsumedCoalesced" => RetryAfterConsumed(coalesced: true),
        "ParkedSeparate" => GrantedWhileParkedRetry(coalesced: false),
        "ParkedCoalesced" => GrantedWhileParkedRetry(coalesced: true),
        "OlderUnpublished" => OlderUnpublished(),
        "MultipleOlder" => MultipleOlder(),
        "MigrationCommit" => Migration(abort: false),
        "MigrationAbort" => Migration(abort: true),
        "AttachRefusal" => AttachRefusal(),
        "Reuse" => Reuse(),
        _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
    };

    /// <summary>D12 retry: older slot 0, target 1, newer slot 2 waiting with H = 0; the target retries, then H rises one decision at a time.</summary>
    private static AllocatorHarness RetryRepublish(bool coalesced)
    {
        var x = WaitingSlots(3, published: 3);
        var before = x.Allocator.GetSlot(1);
        var issued = x.Allocator.NextTicket;
        var republished = x.CoalescedRepublications;
        Retry(x, 1, coalesced);

        var after = x.Allocator.GetSlot(1);
        Assert.Equal(coalesced ? republished + 1 : republished, x.CoalescedRepublications);
        Assert.Equal(before.Version, after.Version);
        Assert.Equal(before.Ticket, after.Ticket);
        Assert.Equal(0, after.CarriedTicket);
        Assert.Equal(issued, x.Allocator.NextTicket);
        Assert.Equal(before.Service, after.Service);
        Assert.Equal(before.Generation + 1, after.Generation);
        Assert.True(x.Allocator.GetSlot(0).Ticket < after.Ticket && after.Ticket < x.Allocator.GetSlot(2).Ticket);

        for (var k = 0; k < 3; k++)
        {
            var instruction = Decide(x, k);
            Assert.Equal(k, instruction.Slot);
            Assert.Equal(x.JobGeneration(k), instruction.Generation);
            Assert.True(x.Attach(k));
        }

        Assert.Equal(before.Generation + 1, x.Allocator.GetHelper(1).SourceGeneration);
        Assert.Equal(0, x.G4!.Violations);
        return x;
    }

    /// <summary>D12 consumed retry: the target (oldest ticket) is granted, then retries before its helper attaches.</summary>
    private static AllocatorHarness RetryAfterConsumed(bool coalesced)
    {
        var x = WaitingSlots(3, published: 0);
        foreach (var s in (int[])[1, 0, 2])
        {
            x.Publish(s);
            x.Flush();
        }

        var consumed = x.Allocator.GetSlot(1).Ticket;
        var grant = Decide(x, 0);
        Assert.Equal(1, grant.Slot);
        Assert.Equal(0, x.Allocator.GetSlot(1).Ticket);
        var issued = x.Allocator.NextTicket;

        Retry(x, 1, coalesced);
        var retried = x.Allocator.GetSlot(1);
        Assert.Equal((0L, 0L), (retried.Ticket, retried.CarriedTicket));
        Assert.Equal(issued, x.Allocator.NextTicket);
        Assert.Equal(grant.Generation + 1, retried.Generation);

        // The attach issued for the previous picture is refused; the release gives the slot a tail ticket and the helper re-selects.
        Assert.False(x.Attach(0));
        Assert.Equal(0, x.Allocator.GetHelper(0).SourceSlot);
        var tail = x.Allocator.GetSlot(1).Ticket;
        Assert.Equal(issued + 1, tail);
        Assert.True(tail > x.Allocator.GetSlot(2).Ticket && tail != consumed);

        Assert.Equal(2, Decide(x, 1).Slot);
        var instruction = Decide(x, 2);
        Assert.Equal(1, instruction.Slot);
        Assert.Equal(retried.Generation, instruction.Generation);
        Assert.True(x.Attach(2));
        Assert.Equal(0, x.G4!.Violations);
        return x;
    }

    /// <summary>D12 granted while parked: the grant is made on publication; the retry happens before the helper wakes.</summary>
    private static AllocatorHarness GrantedWhileParkedRetry(bool coalesced)
    {
        var x = Create([1], helpers: 1, processors: 2);
        RegisterAll(x, 1);
        Assert.Equal(WavefrontInstructionKind.Park, x.Wake(0).Kind);
        x.Publish(0);
        x.Flush();
        var grant = x.Allocator.GetHelper(0);
        Assert.Equal(WavefrontHelperStatus.Assigned, grant.Status);

        Retry(x, 0, coalesced);
        var instruction = x.Wake(0);
        Assert.Equal(WavefrontInstructionKind.Attach, instruction.Kind);
        Assert.Equal(grant.SourceGeneration + 1, instruction.Generation);
        Assert.True(x.Attach(0));
        Assert.Equal(0, x.G4!.Violations);
        return x;
    }

    /// <summary>Older slot 0 unpublished (carrying its ticket) when target 1 starts waiting; newer slot 2 after.</summary>
    private static AllocatorHarness OlderUnpublished()
    {
        var x = WaitingSlots(3, published: 0);
        x.Publish(0);
        x.Flush();
        var older = x.Allocator.GetSlot(0).Ticket;
        x.Complete(0);
        x.Flush();
        x.Publish(1);
        x.Flush();
        x.Publish(2);
        x.Flush();
        Assert.Equal(older, x.Allocator.GetSlot(0).CarriedTicket);

        Assert.Equal(1, Decide(x, 0).Slot);
        x.Publish(0);
        x.Flush();
        Assert.Equal(older, x.Allocator.GetSlot(0).Ticket);
        Assert.Equal(0, Decide(x, 1).Slot);
        Assert.Equal(2, Decide(x, 2).Slot);
        Assert.Equal(0, x.G4!.Violations);
        Assert.Equal(1, x.G4.OriginalWordingExceedances);
        return x;
    }

    /// <summary>Older slots 0–2, target 3, newer slot 4; slots 0 and 1 carry their tickets when the target starts waiting, and all three move around before any decision.</summary>
    private static AllocatorHarness MultipleOlder()
    {
        var x = WaitingSlots(5, published: 3);
        x.Complete(0);
        x.Flush();
        x.Complete(1);
        x.Flush();
        x.Publish(3);
        x.Flush();
        x.Publish(4);
        x.Flush();
        x.Publish(0);
        x.Flush();
        x.Complete(2);
        x.Flush();
        x.Publish(1);
        x.Flush();
        x.Publish(2);
        x.Flush();

        for (var k = 0; k < 5; k++)
        {
            Assert.Equal(k, Decide(x, k).Slot);
        }

        Assert.Equal(0, x.G4!.Violations);
        Assert.Equal(4, x.G4.MaxDecisionsWaited);
        Assert.Equal(2, x.G4.OriginalWordingExceedances);
        return x;
    }

    /// <summary>Slot 0 (cap 3) with two attached helpers, H = 2; slots 1 and 2 waiting; helper 0 reserves slot 1, then commits or aborts.</summary>
    private static AllocatorHarness Migration(bool abort)
    {
        var x = Create([3, 1, 1], helpers: 2, processors: 5);
        RegisterAll(x, 3);
        x.Publish(0);
        x.Flush();
        Activate(x, 0);
        Activate(x, 1);
        x.Publish(1);
        x.Flush();
        x.Publish(2);
        x.Flush();
        var reserved = x.Allocator.GetSlot(1).Ticket;
        var seq = x.Allocator.GrantSeq;
        var issued = x.Allocator.NextTicket;

        Assert.Equal(WavefrontInstructionKind.DetachThenCommit, x.Boundary(0).Kind);
        var destination = x.Allocator.GetSlot(1);
        Assert.Equal((0L, 0L, 1), (destination.Ticket, destination.CarriedTicket, destination.Incoming));
        Assert.Equal(seq + 1, x.Allocator.GrantSeq);
        if (!abort)
        {
            x.Detach(0);
            var instruction = x.Commit(0);
            Assert.Equal(WavefrontInstructionKind.Attach, instruction.Kind);
            Assert.Equal(1, instruction.Slot);
            Assert.Equal(seq + 1, x.Allocator.GrantSeq);
            Assert.Equal(0, x.Allocator.GetSlot(1).Ticket);
            Assert.Equal(issued, x.Allocator.NextTicket);
            Assert.True(x.Attach(0));
        }
        else
        {
            x.OwnerUp();
            x.Detach(0);
            Assert.Equal(WavefrontInstructionKind.Park, x.Commit(0).Kind);
            var tail = x.Allocator.GetSlot(1).Ticket;
            Assert.Equal(issued + 1, tail);
            Assert.True(tail > x.Allocator.GetSlot(2).Ticket && tail != reserved);
            x.OwnerDown();
            Assert.Equal(2, x.Wake(0).Slot);
        }

        Assert.Equal(0, x.G4!.Violations);
        return x;
    }

    /// <summary>Slots 0–2 waiting; slot 0 is granted, its picture ends before the helper attaches, then it publishes again.</summary>
    private static AllocatorHarness AttachRefusal()
    {
        var x = WaitingSlots(3, published: 3);
        Assert.Equal(0, Decide(x, 0).Slot);
        x.Complete(0);
        x.Flush();

        Assert.False(x.Attach(0));
        Assert.Equal(1, x.Allocator.GetHelper(0).SourceSlot);
        Assert.Equal((0L, 0L), (x.Allocator.GetSlot(0).Ticket, x.Allocator.GetSlot(0).CarriedTicket));
        var issued = x.Allocator.NextTicket;
        x.Publish(0);
        x.Flush();
        Assert.Equal(issued + 1, x.Allocator.GetSlot(0).Ticket);
        Assert.True(x.Allocator.GetSlot(0).Ticket > x.Allocator.GetSlot(2).Ticket);
        Assert.Equal(2, Decide(x, 1).Slot);
        Assert.Equal(0, Decide(x, 2).Slot);
        Assert.Equal(0, x.G4!.Violations);
        return x;
    }

    /// <summary>Slot 0 carries its ticket, deregisters and is reused while target 1 waits; H stays 0 until the decisions.</summary>
    private static AllocatorHarness Reuse()
    {
        var x = Create([1, 1], helpers: 2, processors: 4);
        RegisterAll(x, 2);
        for (var i = 0; i < 3; i++)
        {
            x.OwnerUp();
        }

        x.Publish(0);
        x.Flush();
        var old = x.Allocator.GetSlot(0);
        x.Publish(1);
        x.Flush();
        x.Complete(0);
        x.Flush();
        Assert.Equal(old.Ticket, x.Allocator.GetSlot(0).CarriedTicket);
        x.Deregister(0);
        Assert.Equal(0, x.Register());
        var issued = x.Allocator.NextTicket;
        x.Publish(0);
        x.Flush();

        var reused = x.Allocator.GetSlot(0);
        Assert.NotEqual(old.Version, reused.Version);
        Assert.Equal(issued + 1, reused.Ticket);
        Assert.True(reused.Ticket > x.Allocator.GetSlot(1).Ticket);
        Assert.Equal(0, x.Allocator.Budget);
        x.OwnerDown();
        Assert.Equal(1, Decide(x, 0).Slot);
        Assert.Equal(0, Decide(x, 1).Slot);
        Assert.Equal(0, x.G4!.Violations);
        return x;
    }

    /// <summary>Registers cap-1 slots with as many helpers and enough ineligible owners for H = 0, and publishes the first ones in ticket order.</summary>
    private static AllocatorHarness WaitingSlots(int slots, int published)
    {
        var x = Create(Enumerable.Repeat(1, slots).ToArray(), helpers: slots, processors: 2 * slots);
        RegisterAll(x, slots);
        for (var i = 0; i < slots; i++)
        {
            x.OwnerUp();
        }

        Assert.Equal(0, x.Allocator.Budget);
        for (var s = 0; s < published; s++)
        {
            x.Publish(s);
            x.Flush();
        }

        return x;
    }

    /// <summary>A retry: the picture completes and the next generation is published, absorbed separately or coalesced.</summary>
    private static void Retry(AllocatorHarness x, int s, bool coalesced)
    {
        x.Complete(s);
        if (!coalesced)
        {
            x.Flush();
        }

        x.Publish(s);
        x.Flush();
    }

    /// <summary>One qualifying decision: an ineligible owner leaves (H + 1) and a parked helper selects.</summary>
    private static WavefrontInstruction Decide(AllocatorHarness x, int h)
    {
        x.OwnerDown();
        var instruction = x.Wake(h);
        Assert.Equal(WavefrontInstructionKind.Attach, instruction.Kind);
        return instruction;
    }

    // ---------------------------------------------------------------- support

    /// <summary>The build configuration.</summary>
#if DEBUG
    private const string Configuration = "Debug";
#else
    private const string Configuration = "Release";
#endif

    /// <summary>The steps per random walk.</summary>
    private const int RandomSteps = 100_000;

    /// <summary>Writes a result to the test output and, if <c>RTSP_WAVEFRONT_ALLOCATOR_EVIDENCE</c> names a file, appends it there.</summary>
    /// <param name="line">The result.</param>
    internal static void Report(string line)
    {
        line = string.Create(CultureInfo.InvariantCulture, $"{line}");
        TestContext.Current.TestOutputHelper?.WriteLine(line);
        if (Environment.GetEnvironmentVariable("RTSP_WAVEFRONT_ALLOCATOR_EVIDENCE") is { Length: > 0 } path)
        {
            lock (Seeds)
            {
                File.AppendAllText(path, line + Environment.NewLine);
            }
        }
    }

    /// <summary>Creates a harness with the ledger, the G4 monitor and replay injection enabled.</summary>
    private static AllocatorHarness Create(int[] caps, int helpers, int processors, int quantum = 4, int rowWidth = 1) =>
        new(caps, helpers, processors, reserved: 0, quantum, rowWidth, maxExtraOwners: 0, trackLedger: true, trackG4: true, injectReplays: true);

    /// <summary>Registers slots 0..count-1.</summary>
    private static void RegisterAll(AllocatorHarness x, int count)
    {
        for (var s = 0; s < count; s++)
        {
            Assert.Equal(s, x.Register());
        }
    }

    /// <summary>Publishes slots 0..count-1 and absorbs them in one section.</summary>
    private static void PublishAll(AllocatorHarness x, int count)
    {
        for (var s = 0; s < count; s++)
        {
            x.Publish(s);
        }

        x.Flush();
    }

    /// <summary>Wakes a helper if parked and attaches it.</summary>
    private static void Activate(AllocatorHarness x, int h)
    {
        if (x.Phase(h) == HelperPhase.Idle)
        {
            Assert.Equal(WavefrontInstructionKind.Attach, x.Wake(h).Kind);
        }

        Assert.True(x.Attach(h));
    }

    /// <summary>Slot 0 (cap 3) with helpers 0 and 1 attached, slot 1 (cap 1) published and waiting; helper 2 (if any) parked or not yet woken; H = 2.</summary>
    private static AllocatorHarness MoveSetup(int helpers, int extraOwners, int rowWidth = 1)
    {
        var x = Create([3, 1], helpers, processors: 4 + extraOwners, rowWidth: rowWidth);
        RegisterAll(x, 2);
        for (var i = 0; i < extraOwners; i++)
        {
            x.OwnerUp();
        }

        Assert.Equal(2, x.Allocator.Budget);
        x.Publish(0);
        x.Flush();
        Activate(x, 0);
        Activate(x, 1);
        x.Publish(1);
        x.Flush();
        Assert.Equal(0, x.Allocator.GetSlot(1).Occupancy);
        return x;
    }

    /// <summary>Slot 0 with helper 0 alone, slot 1 waiting, H = 1, Q = 2: helper 0 has just been told to move after Q units.</summary>
    private static AllocatorHarness QuantumMoveSetup()
    {
        var x = Create([3, 1], helpers: 1, processors: 3, quantum: 2);
        RegisterAll(x, 2);
        x.Publish(0);
        x.Flush();
        Activate(x, 0);
        x.Publish(1);
        x.Flush();
        Assert.Equal(WavefrontInstructionKind.Stay, x.Boundary(0).Kind);
        Assert.Equal(WavefrontInstructionKind.DetachThenCommit, x.Boundary(0).Kind);
        return x;
    }

    /// <summary>Asserts an aborted commit: the reservation and the budget unit were released once, then a fresh selection.</summary>
    private static void AssertAborted(AllocatorHarness x, int destination, int busyBefore, WavefrontInstruction instruction)
    {
        Assert.Equal(-1, x.Allocator.GetHelper(0).DestinationSlot);
        var regranted = instruction.Kind == WavefrontInstructionKind.Attach ? 1 : 0;
        Assert.Equal(busyBefore - 1 + regranted, x.Allocator.Busy);
        var slot = x.Allocator.GetSlot(destination);
        Assert.Equal(regranted == 1 && instruction.Slot == destination ? 1 : 0, slot.Occupancy);
    }

    /// <summary>Drives one helper by one protocol step (every unit takes the lock), counting grants per slot; returns 1 for a commit.</summary>
    private static int Step(AllocatorHarness x, int h, int[] grants)
    {
        var seq = new long[x.SlotCount];
        for (var s = 0; s < seq.Length; s++)
        {
            seq[s] = x.Allocator.GetSlot(s).LastGrantSeq;
        }

        var commit = 0;
        switch (x.Phase(h))
        {
            case HelperPhase.Idle:
                x.Wake(h);
                break;
            case HelperPhase.AttachPending:
                x.Attach(h);
                break;
            case HelperPhase.Working:
                x.Boundary(h);
                break;
            case HelperPhase.MustDetachReport:
            case HelperPhase.MustDetachCommit:
                x.Detach(h);
                break;
            case HelperPhase.DetachedReport:
                x.Report(h);
                break;
            case HelperPhase.DetachedCommit:
                commit = x.Commit(h).Kind == WavefrontInstructionKind.Attach ? 1 : 0;
                break;
            default:
                break;
        }

        for (var s = 0; s < seq.Length; s++)
        {
            if (x.Allocator.GetSlot(s).LastGrantSeq != seq[s])
            {
                grants[s]++;
            }
        }

        return commit;
    }

    /// <summary>Runs a seeded random walk in episodes until the step count is reached.</summary>
    private static WalkResult RandomWalk(int seed, int steps)
    {
        var random = new Random(seed);
        var result = new WalkResult();
        var trace = default(UInt128);
        Span<AllocatorAction> actions = stackalloc AllocatorAction[128];
        Span<AllocatorAction> ordinary = stackalloc AllocatorAction[128];
        Span<AllocatorAction> retires = stackalloc AllocatorAction[128];
        var x = NewWalkHarness(random);
        var step = 0;
        var history = new Queue<string>();
        var extendedSeen = 0;
        while (step < steps)
        {
            var n = x.EnabledActions(actions, faults: true);
            int o = 0, r = 0;
            var shutdown = false;
            for (var i = 0; i < n; i++)
            {
                switch (actions[i].Kind)
                {
                    case AllocatorActionKind.Shutdown:
                        shutdown = true;
                        break;
                    case AllocatorActionKind.Retire:
                        retires[r++] = actions[i];
                        break;
                    default:
                        ordinary[o++] = actions[i];
                        break;
                }
            }

            AllocatorAction action;
            if (shutdown && random.Next(5000) == 0)
            {
                action = new(AllocatorActionKind.Shutdown, -1);
                result.Shutdowns++;
            }
            else if (r > 0 && (o == 0 || random.Next(1500) == 0))
            {
                action = retires[random.Next(r)];
                result.Retires++;
            }
            else if (o > 0)
            {
                action = ordinary[random.Next(o)];
            }
            else
            {
                EndEpisode(x, result);
                x = NewWalkHarness(random);
                extendedSeen = 0;
                history.Clear();
                continue;
            }

            try
            {
                if (action.Kind == AllocatorActionKind.Commit)
                {
                    // A commit converts the reservation without a new grant; an abort's fresh selection takes a new turn.
                    var seq = x.Allocator.GrantSeq;
                    var instruction = x.Commit(action.Index);
                    var committed = instruction.Kind == WavefrontInstructionKind.Attach && x.Allocator.GrantSeq == seq;
                    result.Commits += committed ? 1 : 0;
                    result.Aborts += committed ? 0 : 1;
                }
                else
                {
                    x.Apply(action);
                }
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"D2 seed={seed} failed at step {step} applying {action}", ex);
            }

            trace = (trace * 31) ^ x.Fingerprint();
            step++;
            history.Enqueue($"{action} -> {Describe(x)}");
            if (history.Count > 60)
            {
                history.Dequeue();
            }

            if (x.G4!.Violations != extendedSeen)
            {
                extendedSeen = x.G4.Violations;
                result.ViolationTrace ??= $"{x.G4.LastViolation} at step {step}:{Environment.NewLine}{string.Join(Environment.NewLine, history)}";
            }
            if (x.Allocator.RunningHelpers == 0 || (x.Allocator.Stopping && AllTerminal(x)))
            {
                EndEpisode(x, result);
                x = NewWalkHarness(random);
                extendedSeen = 0;
                history.Clear();
            }
        }

        EndEpisode(x, result);
        result.TraceHash = trace;
        return result;
    }

    /// <summary>Creates a random-walk harness with a varied configuration.</summary>
    private static AllocatorHarness NewWalkHarness(Random random)
    {
        var slots = 2 + random.Next(5);
        var caps = new int[slots];
        for (var s = 0; s < slots; s++)
        {
            caps[s] = 1 + random.Next(4);
        }

        var helpers = 1 + random.Next(8);
        var reserved = random.Next(2);
        var processors = slots + helpers + reserved - random.Next(3);
        return new AllocatorHarness(caps, helpers, Math.Max(1, processors), reserved, quantum: 1 + random.Next(4), rowWidth: 1 + random.Next(3), maxExtraOwners: 3, trackLedger: true, trackG4: true, injectReplays: true);
    }

    /// <summary>Describes the slots and helper records compactly.</summary>
    private static string Describe(AllocatorHarness x)
    {
        var parts = new List<string>();
        for (var s = 0; s < x.SlotCount; s++)
        {
            var v = x.Allocator.GetSlot(s);
            parts.Add(v.Registered
                ? $"s{s}[v{v.Version} cap{v.Cap} {(v.Published ? "P" : "-")}{(v.HasWork ? "W" : "-")} g{v.Generation} occ{v.Granted}+{v.Incoming} t{v.Ticket} c{v.CarriedTicket} svc{v.Service} seq{v.LastGrantSeq}]"
                : $"s{s}[-]");
        }

        for (var h = 0; h < x.HelperCount; h++)
        {
            var r = x.Allocator.GetHelper(h);
            parts.Add($"h{h}[{r.Status} {x.Phase(h)} src{r.SourceSlot} dst{r.DestinationSlot}]");
        }

        return $"H{x.Allocator.Budget} busy{x.Allocator.Busy} {string.Join(' ', parts)}";
    }

    /// <summary>Returns whether every helper has exited or retired.</summary>
    private static bool AllTerminal(AllocatorHarness x)
    {
        for (var h = 0; h < x.HelperCount; h++)
        {
            if (x.Phase(h) is not (HelperPhase.Exited or HelperPhase.Retired))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Ends an episode: records its counters; after a complete shutdown, also deregisters every owner and checks that every counter is zero.</summary>
    private static void EndEpisode(AllocatorHarness x, WalkResult result)
    {
        result.Episodes++;
        result.Calls += x.Calls;
        result.Replays += x.ReplaysRejected;
        result.G4Checked += x.G4!.CheckedGrants;
        result.G4Original += x.G4.OriginalWordingExceedances;
        result.G4Revised += x.G4.RevisedViolations;
        result.G4EntryAhead += x.G4.EntryAheadViolations;
        result.G4Skipped += x.G4.SkippedDecisions;
        result.G4Consumed += x.G4.ConsumedAhead;
        result.G4Uncertain += x.G4.UncertainDecisions;
        result.CoalescedRetries += x.CoalescedRepublications;
        if (!AllTerminal(x))
        {
            return;
        }

        Assert.Equal(0, x.Allocator.Busy);
        for (var s = 0; s < x.SlotCount; s++)
        {
            if (!x.IsRegistered(s))
            {
                continue;
            }

            Assert.Equal(0, x.Allocator.GetSlot(s).Occupancy);
            Assert.Equal(0, x.JobAttached(s));
            if (x.JobOpen(s))
            {
                x.Complete(s);
            }

            x.Deregister(s);
        }

        Assert.Equal(0, x.Allocator.ActiveOwners - x.ExtraOwners);
    }

    /// <summary>A random walk's counters.</summary>
    private sealed class WalkResult
    {
        /// <summary>Gets or sets the episodes.</summary>
        public int Episodes { get; set; }

        /// <summary>Gets or sets the checked allocator calls.</summary>
        public long Calls { get; set; }

        /// <summary>Gets or sets the injected stale calls.</summary>
        public long Replays { get; set; }

        /// <summary>Gets or sets the committed moves.</summary>
        public int Commits { get; set; }

        /// <summary>Gets or sets the aborted commits.</summary>
        public int Aborts { get; set; }

        /// <summary>Gets or sets the retirements.</summary>
        public int Retires { get; set; }

        /// <summary>Gets or sets the shutdowns.</summary>
        public int Shutdowns { get; set; }

        /// <summary>Gets or sets the G4 grants checked.</summary>
        public int G4Checked { get; set; }

        /// <summary>Gets or sets the exceedances of the bound as originally worded (diagnostic).</summary>
        public int G4Original { get; set; }

        /// <summary>Gets or sets the revised-bound violations.</summary>
        public int G4Revised { get; set; }

        /// <summary>Gets or sets the grants that consumed an older ticket outside a target's counted set.</summary>
        public int G4EntryAhead { get; set; }

        /// <summary>Gets or sets the decisions made while a target waited that consumed no counted ticket.</summary>
        public int G4Skipped { get; set; }

        /// <summary>Gets or sets the counted older tickets consumed.</summary>
        public int G4Consumed { get; set; }

        /// <summary>Gets or sets the decisions not counted because eligibility at the decision was unknown.</summary>
        public int G4Uncertain { get; set; }

        /// <summary>Gets or sets the absorptions of a newer generation over a published picture (coalesced unpublish and republish).</summary>
        public long CoalescedRetries { get; set; }

        /// <summary>Gets or sets the recent history at the first revised-G4 violation, or null.</summary>
        public string? ViolationTrace { get; set; }

        /// <summary>Gets or sets the hash of the per-step fingerprints.</summary>
        public UInt128 TraceHash { get; set; }
    }
}
