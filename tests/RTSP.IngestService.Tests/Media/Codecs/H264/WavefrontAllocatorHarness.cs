// A test-side model around WavefrontAllocator: owners that register slots and publish, run out of work and complete
// pictures through a mailbox; jobs that admit and detach helpers; and helpers that follow the instructions they are
// given, keep their pending service and units locally, and present the operation token of their last instruction. Every
// allocator call goes through a critical section that first syncs the hasWork inputs and absorbs the mailbox, exactly as
// the threaded scheduler will, and every call is followed by a check of invariants I1–I9 of the Stage 3 design (§5.11),
// of the exact charge the call was entitled to make, and optionally of the per-incarnation service ledger, the G4 event
// bound and the rejection of stale and out-of-order calls. Canonical state keys let the exhaustive exploration merge
// states that differ only in the absolute values of monotone counters.

using RTSP.IngestService.Media.Codecs.Video.H264.Encoder;

namespace RTSP.IngestService.Tests.Media.Codecs.H264;

/// <summary>A model helper's protocol position.</summary>
internal enum HelperPhase : byte
{
    /// <summary>Parked, waiting for a wake.</summary>
    Idle,

    /// <summary>Holding an attach instruction it has not yet carried out.</summary>
    AttachPending,

    /// <summary>Attached and coding.</summary>
    Working,

    /// <summary>Told to detach and report.</summary>
    MustDetachReport,

    /// <summary>Told to detach and commit a move.</summary>
    MustDetachCommit,

    /// <summary>Detached; must call OnDetached.</summary>
    DetachedReport,

    /// <summary>Detached; must call CommitMove.</summary>
    DetachedCommit,

    /// <summary>Left the pool at shutdown.</summary>
    Exited,

    /// <summary>Retired after a fault.</summary>
    Retired,
}

/// <summary>A model action.</summary>
internal enum AllocatorActionKind : byte
{
    /// <summary>An owner registers (owner and slot).</summary>
    Register,

    /// <summary>An owner publishes a new picture.</summary>
    Publish,

    /// <summary>A picture's claimable work runs out.</summary>
    RunOut,

    /// <summary>An owner completes its picture (no helper attached) and unpublishes.</summary>
    Complete,

    /// <summary>An owner deregisters (slot and owner).</summary>
    Deregister,

    /// <summary>An ineligible owner registers (the budget falls).</summary>
    OwnerUp,

    /// <summary>An ineligible owner deregisters (the budget rises).</summary>
    OwnerDown,

    /// <summary>The scheduler stops.</summary>
    Shutdown,

    /// <summary>A parked helper wakes.</summary>
    Wake,

    /// <summary>A helper carries out its attach instruction.</summary>
    Attach,

    /// <summary>A helper completes a code row on the fast path, without the lock.</summary>
    Unit,

    /// <summary>A helper completes a code row and takes the lock (Reevaluate).</summary>
    Boundary,

    /// <summary>A helper leaves its job on abort, cancellation or an exception.</summary>
    Abort,

    /// <summary>A helper detaches as instructed.</summary>
    Detach,

    /// <summary>A detached helper reports (OnDetached).</summary>
    Report,

    /// <summary>A detached migrating helper commits (CommitMove).</summary>
    Commit,

    /// <summary>A helper retires after a scheduler fault.</summary>
    Retire,
}

/// <summary>A model action and its slot or helper index.</summary>
/// <param name="Kind">The action.</param>
/// <param name="Index">The slot or helper, or -1.</param>
internal readonly record struct AllocatorAction(AllocatorActionKind Kind, int Index)
{
    /// <inheritdoc/>
    public override string ToString() => Index < 0 ? Kind.ToString() : $"{Kind}({Index})";
}

/// <summary>A slot incarnation's service ledger, in macroblocks.</summary>
internal sealed class IncarnationLedger
{
    /// <summary>Gets or sets the rows completed for the incarnation by helpers.</summary>
    public long Completed { get; set; }

    /// <summary>Gets or sets the amount charged to it by accepted calls.</summary>
    public long Charged { get; set; }

    /// <summary>Gets or sets the amount reported after the incarnation ended, and discarded.</summary>
    public long DiscardedStale { get; set; }

    /// <summary>Gets or sets the amount held by helpers that retired, and discarded.</summary>
    public long DiscardedRetire { get; set; }

    /// <summary>Gets or sets the service added by the start-time rule (registration and publication).</summary>
    public long Lift { get; set; }

    /// <summary>Returns a copy.</summary>
    /// <returns>The copy.</returns>
    public IncarnationLedger Copy() => (IncarnationLedger)MemberwiseClone();
}

/// <summary>
/// Checks the revised G4 event bound: when slot t becomes waiting with ticket k, A is the number of other registered
/// incarnations holding an outstanding ticket older than k (as their waiting ticket, or carried while unpublished); t is
/// granted or reserved no later than the (A+1)-th qualifying decision made while it is waiting.
/// </summary>
/// <remarks>
/// Besides the bound it checks the proof's steps directly. Each record keeps its counted set (slot and ticket value of
/// every older outstanding ticket). A grant or reservation to a slot holding a ticket older than an open target's must
/// consume a member of that target's set, each member at most once (no ticket enters ahead, none is consumed twice), and
/// a decision made while the target is waiting must consume a member (the target is served once its set is exhausted).
/// The bound as originally worded in design §6.6 (only slots waiting at that moment counted) is tracked as a diagnostic.
/// Violations are counted, not thrown, so a scenario can assert on each.
/// </remarks>
internal sealed class G4Monitor
{
    /// <summary>The open waiting records by slot.</summary>
    private readonly Record[] _records;

    /// <summary>Whether a slot has an open record.</summary>
    private readonly bool[] _open;

    /// <summary>The counted sets: [t * slots + u] is the older ticket slot u held when t started waiting, until consumed; otherwise 0.</summary>
    private readonly long[] _ahead;

    /// <summary>Initializes a new instance of the <see cref="G4Monitor"/> class.</summary>
    /// <param name="slots">The slot count.</param>
    public G4Monitor(int slots)
    {
        _records = new Record[slots];
        _open = new bool[slots];
        _ahead = new long[slots * slots];
    }

    /// <summary>Gets the grants observed for a tracked waiting record.</summary>
    public int CheckedGrants { get; private set; }

    /// <summary>Gets the grants later than the bound as originally worded allows (diagnostic; the original wording omits outstanding tickets that are not waiting).</summary>
    public int OriginalWordingExceedances { get; private set; }

    /// <summary>Gets the grants later than the revised bound allows.</summary>
    public int RevisedViolations { get; private set; }

    /// <summary>Gets the grants that consumed a ticket older than an open target's that was not in its counted set, or a member a second time.</summary>
    public int EntryAheadViolations { get; private set; }

    /// <summary>Gets the decisions made while a target was waiting throughout the call that did not consume a member of its counted set.</summary>
    public int SkippedDecisions { get; private set; }

    /// <summary>Gets the members of counted sets consumed.</summary>
    public int ConsumedAhead { get; private set; }

    /// <summary>Gets the largest number of qualifying decisions a tracked slot waited.</summary>
    public int MaxDecisionsWaited { get; private set; }

    /// <summary>Gets the decisions not counted against a slot that was waiting before the call but not after it (eligibility at the decision unknown).</summary>
    public int UncertainDecisions { get; private set; }

    /// <summary>Gets a description of the latest revised-bound or counted-set violation, or null.</summary>
    public string? LastViolation { get; private set; }

    /// <summary>Gets the total of every violation counter of the revised guarantee.</summary>
    public int Violations => RevisedViolations + EntryAheadViolations + SkippedDecisions;

    /// <summary>Returns a copy.</summary>
    /// <returns>The copy.</returns>
    public G4Monitor Copy()
    {
        var copy = new G4Monitor(_records.Length)
        {
            CheckedGrants = CheckedGrants,
            OriginalWordingExceedances = OriginalWordingExceedances,
            RevisedViolations = RevisedViolations,
            EntryAheadViolations = EntryAheadViolations,
            SkippedDecisions = SkippedDecisions,
            ConsumedAhead = ConsumedAhead,
            MaxDecisionsWaited = MaxDecisionsWaited,
            UncertainDecisions = UncertainDecisions,
        };
        _records.CopyTo(copy._records, 0);
        _open.CopyTo(copy._open, 0);
        _ahead.CopyTo(copy._ahead, 0);
        return copy;
    }

    /// <summary>Observes one allocator call.</summary>
    /// <param name="pre">The slots before the call.</param>
    /// <param name="post">The slots after it.</param>
    /// <remarks>
    /// One call can make several qualifying decisions (GrantParked) and grant the same slot more than once, so only the
    /// slot's last sequence number is visible. The first grant to a slot in a call consumes the ticket it held before the
    /// call (waiting, or carried and restored by a publication in the same absorption); later grants in the call find it
    /// occupied, holding no ticket. A slot still waiting after the call waited through every decision of the call (the
    /// global sequence delta); a tracked slot granted in the call waited through the grants that consumed members of its
    /// counted set (they sort before it).
    /// </remarks>
    /// <param name="preSeq">The allocator's grant sequence before the call.</param>
    /// <param name="postSeq">The allocator's grant sequence after it.</param>
    public void Observe(ReadOnlySpan<WavefrontSlotState> pre, ReadOnlySpan<WavefrontSlotState> post, long preSeq, long postSeq)
    {
        var r = post.Length;
        var decisions = (int)(postSeq - preSeq);
        Span<bool> grantedInCall = stackalloc bool[r];
        Span<int> consumed = stackalloc int[r];
        consumed.Clear();
        for (var s = 0; s < r; s++)
        {
            var live = post[s].Registered && post[s].Version == pre[s].Version;
            grantedInCall[s] = live && post[s].LastGrantSeq != pre[s].LastGrantSeq;
            if (!live)
            {
                Close(s);
            }
        }

        for (var g = 0; g < r; g++)
        {
            var held = pre[g].Ticket != 0 ? pre[g].Ticket : pre[g].CarriedTicket;
            if (!grantedInCall[g] || held == 0)
            {
                continue;
            }

            for (var t = 0; t < r; t++)
            {
                if (t == g || !_open[t] || held >= _records[t].Ticket)
                {
                    continue;
                }

                ref var member = ref _ahead[(t * r) + g];
                if (member == held)
                {
                    member = 0;
                    consumed[t]++;
                    ConsumedAhead++;
                }
                else
                {
                    EntryAheadViolations++;
                    LastViolation = $"slot {g} granted with ticket {held}, older than slot {t}'s ticket {_records[t].Ticket}, outside its counted set (member {member})";
                }
            }
        }

        for (var t = 0; t < r; t++)
        {
            if (!_open[t])
            {
                continue;
            }

            if (!grantedInCall[t])
            {
                if (IsWaiting(pre[t]) && IsWaiting(post[t]))
                {
                    _records[t].Decisions += decisions;
                    if (consumed[t] != decisions)
                    {
                        SkippedDecisions++;
                        LastViolation = $"slot {t} ticket {_records[t].Ticket}: waited through {decisions} decisions that consumed {consumed[t]} counted tickets";
                    }
                }
                else if (IsWaiting(pre[t]))
                {
                    // It stopped waiting within the call; whether it was still eligible at its decisions is unknown.
                    UncertainDecisions += decisions;
                }

                continue;
            }

            var record = _records[t];
            record.Decisions += consumed[t];
            Close(t);
            CheckedGrants++;
            MaxDecisionsWaited = Math.Max(MaxDecisionsWaited, record.Decisions);
            if (record.Decisions > record.OriginalAhead)
            {
                OriginalWordingExceedances++;
            }

            if (record.Decisions > record.RevisedAhead)
            {
                RevisedViolations++;
                LastViolation = $"slot {t} ticket {record.Ticket}: {record.Decisions} decisions waited, revised A {record.RevisedAhead}";
            }
        }

        for (var s = 0; s < r; s++)
        {
            if (!IsWaiting(post[s]) || (_open[s] && _records[s].Ticket == post[s].Ticket))
            {
                continue;
            }

            Close(s);
            int original = 0, revised = 0;
            var ticket = post[s].Ticket;
            for (var u = 0; u < r; u++)
            {
                if (u == s || !post[u].Registered)
                {
                    continue;
                }

                if (IsWaiting(post[u]) && post[u].Ticket < ticket)
                {
                    original++;
                }

                var held = post[u].Ticket != 0 ? post[u].Ticket : post[u].CarriedTicket;
                if (held != 0 && held < ticket)
                {
                    revised++;
                    _ahead[(s * r) + u] = held;
                }
            }

            _records[s] = new Record(ticket, original, revised, 0);
            _open[s] = true;
        }
    }

    /// <summary>Returns whether a slot is waiting: eligible with zero occupancy.</summary>
    private static bool IsWaiting(in WavefrontSlotState s) =>
        s.Registered && s.Eligible && s.Published && s.HasWork && s.Occupancy == 0 && s.Cap > 0;

    /// <summary>Closes a slot's record and clears its counted set.</summary>
    private void Close(int s)
    {
        _open[s] = false;
        _ahead.AsSpan(s * _records.Length, _records.Length).Clear();
    }

    /// <summary>A waiting record.</summary>
    /// <param name="Ticket">The ticket it waits with.</param>
    /// <param name="OriginalAhead">Waiting slots with an older ticket when it started waiting (the original wording of A).</param>
    /// <param name="RevisedAhead">Registered incarnations holding an older outstanding ticket, waiting or carried (the revised A).</param>
    /// <param name="Decisions">Qualifying decisions made while it was waiting.</param>
    private record struct Record(long Ticket, int OriginalAhead, int RevisedAhead, int Decisions);
}

/// <summary>The model around a <see cref="WavefrontAllocator"/>.</summary>
internal sealed class AllocatorHarness
{
    /// <summary>The slot caps, by slot index.</summary>
    private readonly int[] _caps;

    /// <summary>The processor count given to the allocator.</summary>
    private readonly int _processors;

    /// <summary>The reserved processors given to the allocator.</summary>
    private readonly int _reserved;

    /// <summary>The most ineligible owners the exploration adds.</summary>
    private readonly int _maxExtraOwners;

    /// <summary>The helper models.</summary>
    private readonly HelperModel[] _helpers;

    /// <summary>The job models, by slot.</summary>
    private readonly JobModel[] _jobs;

    /// <summary>The owner models, by slot.</summary>
    private readonly OwnerModel[] _owners;

    /// <summary>Scratch: mail for one section.</summary>
    private readonly WavefrontSlotMail[] _mail;

    /// <summary>Scratch: slots before a call.</summary>
    private readonly WavefrontSlotState[] _pre;

    /// <summary>Scratch: slots after a call.</summary>
    private readonly WavefrontSlotState[] _post;

    /// <summary>Scratch: helper records before a call.</summary>
    private readonly WavefrontHelperState[] _preHelpers;

    /// <summary>The service ledger by (slot, version), or null when not tracked.</summary>
    private readonly Dictionary<(int Slot, int Version), IncarnationLedger>? _ledger;

    /// <summary>Owners registered by the model (slot owners and extra owners).</summary>
    private int _ownerCount;

    /// <summary>Ineligible owners registered.</summary>
    private int _extraOwners;

    /// <summary>Busy before the current call.</summary>
    private int _preBusy;

    /// <summary>Discarded charge before the current call.</summary>
    private long _preDiscarded;

    /// <summary>The grant sequence before the current call.</summary>
    private long _preSeq;

    /// <summary>The last ticket issued before the current call.</summary>
    private long _preNextTicket;

    /// <summary>The helper whose instruction is being applied (its model lags the allocator until Apply), or -1.</summary>
    private int _applying = -1;

    /// <summary>Initializes a new instance of the <see cref="AllocatorHarness"/> class.</summary>
    /// <param name="caps">The slot caps; the slot count is their number.</param>
    /// <param name="helpers">The helper count.</param>
    /// <param name="processors">The processor count.</param>
    /// <param name="reserved">The reserved processors.</param>
    /// <param name="quantum">The quantum Q.</param>
    /// <param name="rowWidth">Macroblocks per code row.</param>
    /// <param name="maxExtraOwners">The most ineligible owners the exploration adds.</param>
    /// <param name="trackLedger">Whether to keep the per-incarnation ledger.</param>
    /// <param name="trackG4">Whether to monitor the G4 bound.</param>
    /// <param name="injectReplays">Whether to issue stale and out-of-order calls before every helper call.</param>
    public AllocatorHarness(int[] caps, int helpers, int processors, int reserved, int quantum, int rowWidth = 1, int maxExtraOwners = 2, bool trackLedger = false, bool trackG4 = false, bool injectReplays = false)
    {
        _caps = caps;
        _processors = processors;
        _reserved = reserved;
        _maxExtraOwners = maxExtraOwners;
        RowWidth = rowWidth;
        Allocator = new WavefrontAllocator(caps.Length, helpers, processors, reserved, quantum);
        _helpers = new HelperModel[helpers];
        for (var h = 0; h < helpers; h++)
        {
            _helpers[h] = HelperModel.Initial;
        }

        _jobs = new JobModel[caps.Length];
        _owners = new OwnerModel[caps.Length];
        _mail = new WavefrontSlotMail[caps.Length];
        _pre = new WavefrontSlotState[caps.Length];
        _post = new WavefrontSlotState[caps.Length];
        _preHelpers = new WavefrontHelperState[helpers];
        _ledger = trackLedger ? [] : null;
        G4 = trackG4 ? new G4Monitor(caps.Length) : null;
        InjectReplays = injectReplays;
        CheckInvariants();
    }

    /// <summary>Initializes a new instance of the <see cref="AllocatorHarness"/> class as a copy.</summary>
    /// <param name="other">The harness to copy.</param>
    private AllocatorHarness(AllocatorHarness other)
    {
        _caps = other._caps;
        _processors = other._processors;
        _reserved = other._reserved;
        _maxExtraOwners = other._maxExtraOwners;
        RowWidth = other.RowWidth;
        Allocator = other.Allocator.Clone();
        _helpers = (HelperModel[])other._helpers.Clone();
        _jobs = (JobModel[])other._jobs.Clone();
        _owners = (OwnerModel[])other._owners.Clone();
        _mail = new WavefrontSlotMail[other._mail.Length];
        _pre = new WavefrontSlotState[other._pre.Length];
        _post = new WavefrontSlotState[other._post.Length];
        _preHelpers = new WavefrontHelperState[other._preHelpers.Length];
        if (other._ledger is not null)
        {
            _ledger = [];
            foreach (var (key, value) in other._ledger)
            {
                _ledger[key] = value.Copy();
            }
        }

        G4 = other.G4?.Copy();
        InjectReplays = other.InjectReplays;
        _ownerCount = other._ownerCount;
        _extraOwners = other._extraOwners;
        Calls = other.Calls;
        ReplaysRejected = other.ReplaysRejected;
        CoalescedRepublications = other.CoalescedRepublications;
    }

    /// <summary>Gets the allocator.</summary>
    public WavefrontAllocator Allocator { get; }

    /// <summary>Gets the macroblocks per code row.</summary>
    public int RowWidth { get; }

    /// <summary>Gets the G4 monitor, or null.</summary>
    public G4Monitor? G4 { get; }

    /// <summary>Gets a value indicating whether stale and out-of-order calls are issued before every helper call.</summary>
    public bool InjectReplays { get; }

    /// <summary>Gets the allocator calls made (each checked).</summary>
    public long Calls { get; private set; }

    /// <summary>Gets the injected stale or out-of-order calls, all rejected without effect.</summary>
    public long ReplaysRejected { get; private set; }

    /// <summary>Gets the absorbed words that carried a newer published generation over a published picture (an unpublish and republish coalesced).</summary>
    public long CoalescedRepublications { get; private set; }

    /// <summary>Gets the slot count.</summary>
    public int SlotCount => _caps.Length;

    /// <summary>Gets the helper count.</summary>
    public int HelperCount => _helpers.Length;

    /// <summary>Returns a copy with identical state.</summary>
    /// <returns>The copy.</returns>
    public AllocatorHarness Clone() => new(this);

    /// <summary>Returns a helper's protocol position.</summary>
    /// <param name="h">The helper.</param>
    /// <returns>The position.</returns>
    public HelperPhase Phase(int h) => _helpers[h].Phase;

    /// <summary>Returns the units a helper completed since its quantum restarted.</summary>
    /// <param name="h">The helper.</param>
    /// <returns>The units.</returns>
    public int Units(int h) => _helpers[h].Units;

    /// <summary>Returns a helper's pending service.</summary>
    /// <param name="h">The helper.</param>
    /// <returns>The pending macroblocks.</returns>
    public long Pending(int h) => _helpers[h].Pending;

    /// <summary>Returns the slot a helper is attached to, or -1.</summary>
    /// <param name="h">The helper.</param>
    /// <returns>The slot.</returns>
    public int AttachedSlot(int h) => _helpers[h].JobSlot;

    /// <summary>Returns the number of helpers attached to a slot's job.</summary>
    /// <param name="s">The slot.</param>
    /// <returns>The count.</returns>
    public int JobAttached(int s) => _jobs[s].Attached;

    /// <summary>Returns whether a slot's current picture is open.</summary>
    /// <param name="s">The slot.</param>
    /// <returns>Whether it is open.</returns>
    public bool JobOpen(int s) => _jobs[s].Open;

    /// <summary>Gets the ineligible owners registered.</summary>
    public int ExtraOwners => _extraOwners;

    /// <summary>Returns a slot's current picture generation in the owner model.</summary>
    /// <param name="s">The slot.</param>
    /// <returns>The generation.</returns>
    public long JobGeneration(int s) => _jobs[s].Gen;

    /// <summary>Returns whether the owner of a slot is registered.</summary>
    /// <param name="s">The slot.</param>
    /// <returns>Whether it is registered.</returns>
    public bool IsRegistered(int s) => _owners[s].Registered;

    /// <summary>Returns an incarnation's ledger.</summary>
    /// <param name="slot">The slot.</param>
    /// <param name="version">The version.</param>
    /// <returns>The ledger.</returns>
    public IncarnationLedger Ledger(int slot, int version) => Inc(slot, version);

    // ---------------------------------------------------------------- owner actions

    /// <summary>Registers an owner and its slot (the lowest free index).</summary>
    /// <returns>The slot, or -1 when the scheduler is stopping (both registrations denied).</returns>
    public int Register()
    {
        var index = Array.FindIndex(_owners, static o => !o.Registered);
        Require(index >= 0, "no free slot");
        Section();
        Pre();
        var ownerOk = Allocator.RegisterOwner();
        if (!ownerOk)
        {
            Assert.True(Allocator.Stopping);
            Post();
            Pre();
            var denied = Allocator.RegisterSlot(_caps[index]);
            Assert.Equal(WavefrontRegistrationOutcome.Stopping, denied.Outcome);
            Post();
            return -1;
        }

        _ownerCount++;
        Post();
        Pre();
        var registration = Allocator.RegisterSlot(_caps[index]);
        Assert.Equal(WavefrontRegistrationOutcome.Registered, registration.Outcome);
        Assert.Equal(index, registration.Slot);
        Assert.Equal(_pre[index].Version + 1, registration.Version);
        _owners[index] = _owners[index] with { Registered = true, Version = registration.Version, MailGen = 0, MailPublished = false, Dirty = false };
        _jobs[index] = new JobModel { Version = registration.Version };
        if (_ledger is not null)
        {
            Inc(index, registration.Version).Lift += Allocator.GetSlot(index).Service;
        }

        Post();
        return index;
    }

    /// <summary>The owner of a slot publishes a new picture (mail only; absorbed at the next section).</summary>
    /// <param name="s">The slot.</param>
    public void Publish(int s)
    {
        ref var o = ref _owners[s];
        Require(o.Registered && !_jobs[s].Open, "publish needs a registered owner with no open picture");
        var gen = ++o.NextGen;
        _jobs[s] = new JobModel { Version = o.Version, Gen = gen, Open = true, HasWork = true };
        o.MailGen = gen;
        o.MailPublished = true;
        o.Dirty = true;
    }

    /// <summary>The picture of a slot runs out of claimable work.</summary>
    /// <param name="s">The slot.</param>
    public void RunOut(int s)
    {
        Require(_jobs[s].Open && _jobs[s].HasWork, "run-out needs an open picture with work");
        _jobs[s].HasWork = false;
    }

    /// <summary>The owner of a slot completes its picture (no helper attached) and unpublishes (mail only).</summary>
    /// <param name="s">The slot.</param>
    public void Complete(int s)
    {
        Require(_jobs[s].Open && _jobs[s].Attached == 0, "complete needs an open picture with no helper attached (Close waits for attached = 0)");
        _jobs[s].Open = false;
        _jobs[s].HasWork = false;
        _owners[s].MailPublished = false;
        _owners[s].Dirty = true;
    }

    /// <summary>The owner of a slot deregisters (slot, then owner).</summary>
    /// <param name="s">The slot.</param>
    public void Deregister(int s)
    {
        ref var o = ref _owners[s];
        Require(o.Registered && !_jobs[s].Open && _jobs[s].Attached == 0, "deregister needs a closed picture with no helper attached");
        Section();
        Pre();
        Assert.True(Allocator.DeregisterSlot(s, o.Version));
        o.Registered = false;
        o.Dirty = false;
        Post();
        Pre();
        Assert.True(Allocator.DeregisterOwner());
        _ownerCount--;
        Post();
    }

    /// <summary>An ineligible owner registers.</summary>
    /// <returns>Whether it was admitted.</returns>
    public bool OwnerUp()
    {
        Section();
        Pre();
        var ok = Allocator.RegisterOwner();
        Assert.Equal(!Allocator.Stopping, ok);
        if (ok)
        {
            _ownerCount++;
            _extraOwners++;
        }

        Post();
        return ok;
    }

    /// <summary>An ineligible owner deregisters.</summary>
    public void OwnerDown()
    {
        Require(_extraOwners > 0, "no extra owner");
        Section();
        Pre();
        Assert.True(Allocator.DeregisterOwner());
        _ownerCount--;
        _extraOwners--;
        Post();
    }

    /// <summary>The scheduler stops.</summary>
    public void Shutdown()
    {
        Section();
        Pre();
        Allocator.Shutdown();
        var wakes = Allocator.Wakes;
        var expected = 0;
        for (var h = 0; h < _helpers.Length; h++)
        {
            if (_preHelpers[h].Status is not (WavefrontHelperStatus.Retired or WavefrontHelperStatus.Exited))
            {
                Assert.Contains(h, wakes.ToArray());
                expected++;
            }
        }

        Assert.Equal(expected, wakes.Length);
        Post();
    }

    /// <summary>A critical section with nothing but absorption (any helper or owner taking the lock).</summary>
    public void Flush() => Section();

    // ---------------------------------------------------------------- helper actions

    /// <summary>A parked helper wakes.</summary>
    /// <param name="h">The helper.</param>
    /// <returns>The instruction.</returns>
    public WavefrontInstruction Wake(int h)
    {
        Require(_helpers[h].Phase == HelperPhase.Idle, "wake needs a parked helper");
        Section();
        Replays(h);
        Pre();
        var granted = _preHelpers[h].Status == WavefrontHelperStatus.Assigned;
        _applying = h;
        var instruction = Allocator.OnWake(h);
        Post();
        if (granted)
        {
            // Granted while parked: only the generation is refreshed, to the live incarnation's current picture.
            var before = _preHelpers[h];
            var source = Allocator.GetSlot(before.SourceSlot);
            var live = source.Registered && source.Version == before.SourceVersion;
            Assert.Equal(before with { SourceGeneration = live ? source.Generation : before.SourceGeneration }, Allocator.GetHelper(h));
        }

        Apply(h, instruction, issuing: !granted, previousSlot: -1, fromReevaluate: false);
        return instruction;
    }

    /// <summary>A helper carries out its attach instruction: <c>TryAttach</c> succeeds, or <c>OnAttachFailed</c> is called.</summary>
    /// <param name="h">The helper.</param>
    /// <returns>Whether the attach succeeded.</returns>
    public bool Attach(int h)
    {
        ref var m = ref _helpers[h];
        Require(m.Phase == HelperPhase.AttachPending, "attach needs an attach instruction");
        ref var job = ref _jobs[m.TargetSlot];
        if (_owners[m.TargetSlot].Registered && job.Version == m.TargetVersion && job.Open && job.Gen == m.TargetGen && job.Attached < _caps[m.TargetSlot])
        {
            job.Attached++;
            m.JobSlot = m.TargetSlot;
            m.JobVersion = m.TargetVersion;
            m.TargetSlot = -1;
            m.Units = 0;
            m.Phase = HelperPhase.Working;
            CheckInvariants();
            return true;
        }

        Section();
        Replays(h);
        Pre();
        _applying = h;
        var instruction = Allocator.OnAttachFailed(h, m.Op);
        Post();
        Apply(h, instruction, issuing: true, previousSlot: -1, fromReevaluate: false);
        return false;
    }

    /// <summary>A helper completes a code row without taking the lock.</summary>
    /// <param name="h">The helper.</param>
    public void Unit(int h)
    {
        ref var m = ref _helpers[h];
        Require(m.Phase == HelperPhase.Working && _jobs[m.JobSlot].HasWork, "a unit needs an attached helper with work");
        m.Units++;
        CodeRow(ref m);
    }

    /// <summary>A helper completes a unit and takes the lock (Reevaluate).</summary>
    /// <param name="h">The helper.</param>
    /// <param name="codedRow">Whether the unit was a completed code row (otherwise a band or deblock row, or no unit at all when its work ran out).</param>
    /// <returns>The instruction.</returns>
    public WavefrontInstruction Boundary(int h, bool codedRow = true)
    {
        ref var m = ref _helpers[h];
        Require(m.Phase == HelperPhase.Working, "a boundary needs an attached helper");
        m.Units++;
        if (codedRow)
        {
            CodeRow(ref m);
        }

        Section();
        Replays(h);
        Pre();
        var job = _jobs[m.JobSlot];
        _applying = h;
        var instruction = Allocator.Reevaluate(h, m.Op, m.Pending, m.Units, job.Open && job.HasWork);
        Post(chargeHelper: h);
        Apply(h, instruction, issuing: false, previousSlot: -1, fromReevaluate: true);
        return instruction;
    }

    /// <summary>A helper leaves its job on abort, cancellation or an exception (the partly coded row adds nothing).</summary>
    /// <param name="h">The helper.</param>
    public void Abort(int h)
    {
        Require(_helpers[h].Phase == HelperPhase.Working, "abort needs an attached helper");
        JobDetach(h);
        _helpers[h].Phase = HelperPhase.DetachedReport;
        CheckInvariants();
    }

    /// <summary>A helper detaches from its job as instructed.</summary>
    /// <param name="h">The helper.</param>
    public void Detach(int h)
    {
        ref var m = ref _helpers[h];
        Require(m.Phase is HelperPhase.MustDetachReport or HelperPhase.MustDetachCommit, "detach needs a detach instruction");
        JobDetach(h);
        m.Phase = m.Phase == HelperPhase.MustDetachReport ? HelperPhase.DetachedReport : HelperPhase.DetachedCommit;
        CheckInvariants();
    }

    /// <summary>A detached helper reports (OnDetached).</summary>
    /// <param name="h">The helper.</param>
    /// <returns>The instruction.</returns>
    public WavefrontInstruction Report(int h)
    {
        ref var m = ref _helpers[h];
        Require(m.Phase == HelperPhase.DetachedReport, "report needs a detached helper");
        Section();
        Replays(h);
        Pre();
        _applying = h;
        var instruction = Allocator.OnDetached(h, m.Op, m.Pending);
        Post(chargeHelper: h);
        Apply(h, instruction, issuing: true, previousSlot: -1, fromReevaluate: false);
        return instruction;
    }

    /// <summary>A detached migrating helper commits its move (CommitMove).</summary>
    /// <param name="h">The helper.</param>
    /// <returns>The instruction.</returns>
    public WavefrontInstruction Commit(int h)
    {
        ref var m = ref _helpers[h];
        Require(m.Phase == HelperPhase.DetachedCommit, "commit needs a detached migrating helper");
        Assert.Equal(0, m.Pending);
        Section();
        Replays(h);
        Pre();
        var source = _preHelpers[h].SourceSlot;
        var destination = _preHelpers[h].DestinationSlot;
        var seq = Allocator.GrantSeq;
        _applying = h;
        var instruction = Allocator.CommitMove(h, m.Op);
        Post();

        // A commit converts the reservation (no new turn) and names the destination; an abort selects afresh, which may
        // grant any eligible slot, the source included, through a new attach.
        var committed = instruction.Kind == WavefrontInstructionKind.Attach && Allocator.GrantSeq == seq;
        if (committed)
        {
            Assert.Equal(destination, instruction.Slot);
        }

        Apply(h, instruction, issuing: true, previousSlot: committed ? source : -1, fromReevaluate: false);
        return instruction;
    }

    /// <summary>A helper retires after a scheduler fault (detaching first if attached); its pending service is discarded.</summary>
    /// <param name="h">The helper.</param>
    public void Retire(int h)
    {
        ref var m = ref _helpers[h];
        Require(m.Phase is not (HelperPhase.Exited or HelperPhase.Retired), "retire needs a non-terminal helper");
        if (m.JobSlot >= 0)
        {
            JobDetach(h);
            m.Phase = m.Phase == HelperPhase.MustDetachCommit ? HelperPhase.DetachedCommit : HelperPhase.DetachedReport;
        }

        Section();
        Replays(h);
        Pre();
        Assert.True(Allocator.Retire(h));
        if (_ledger is not null && m.Pending != 0)
        {
            Inc(m.PendingSlot, m.PendingVersion).DiscardedRetire += m.Pending;
        }

        m.Pending = 0;
        m.Phase = HelperPhase.Retired;
        Post();
        Assert.False(Allocator.Retire(h));
        CheckInvariants();
    }

    // ---------------------------------------------------------------- exploration

    /// <summary>Lists the enabled actions.</summary>
    /// <param name="buffer">Receives the actions.</param>
    /// <param name="faults">Whether abort and retirement are included.</param>
    /// <returns>The number of actions.</returns>
    public int EnabledActions(Span<AllocatorAction> buffer, bool faults)
    {
        var n = 0;
        if (!Allocator.Stopping && Array.Exists(_owners, static o => !o.Registered))
        {
            buffer[n++] = new(AllocatorActionKind.Register, -1);
        }

        for (var s = 0; s < _owners.Length; s++)
        {
            if (!_owners[s].Registered)
            {
                continue;
            }

            var job = _jobs[s];
            if (!job.Open)
            {
                buffer[n++] = new(AllocatorActionKind.Publish, s);
                if (job.Attached == 0)
                {
                    buffer[n++] = new(AllocatorActionKind.Deregister, s);
                }
            }
            else
            {
                if (job.HasWork)
                {
                    buffer[n++] = new(AllocatorActionKind.RunOut, s);
                }

                if (job.Attached == 0)
                {
                    buffer[n++] = new(AllocatorActionKind.Complete, s);
                }
            }
        }

        if (!Allocator.Stopping && _extraOwners < _maxExtraOwners)
        {
            buffer[n++] = new(AllocatorActionKind.OwnerUp, -1);
        }

        if (_extraOwners > 0)
        {
            buffer[n++] = new(AllocatorActionKind.OwnerDown, -1);
        }

        if (!Allocator.Stopping)
        {
            buffer[n++] = new(AllocatorActionKind.Shutdown, -1);
        }

        for (var h = 0; h < _helpers.Length; h++)
        {
            var m = _helpers[h];
            switch (m.Phase)
            {
                case HelperPhase.Idle:
                    buffer[n++] = new(AllocatorActionKind.Wake, h);
                    break;
                case HelperPhase.AttachPending:
                    buffer[n++] = new(AllocatorActionKind.Attach, h);
                    break;
                case HelperPhase.Working:
                    if (_jobs[m.JobSlot].HasWork && !Allocator.Urgent && m.Units + 1 < Allocator.Quantum)
                    {
                        buffer[n++] = new(AllocatorActionKind.Unit, h);
                    }

                    buffer[n++] = new(AllocatorActionKind.Boundary, h);
                    if (faults)
                    {
                        buffer[n++] = new(AllocatorActionKind.Abort, h);
                    }

                    break;
                case HelperPhase.MustDetachReport:
                case HelperPhase.MustDetachCommit:
                    buffer[n++] = new(AllocatorActionKind.Detach, h);
                    break;
                case HelperPhase.DetachedReport:
                    buffer[n++] = new(AllocatorActionKind.Report, h);
                    break;
                case HelperPhase.DetachedCommit:
                    buffer[n++] = new(AllocatorActionKind.Commit, h);
                    break;
                default:
                    continue;
            }

            if (faults)
            {
                buffer[n++] = new(AllocatorActionKind.Retire, h);
            }
        }

        return n;
    }

    /// <summary>Applies an action.</summary>
    /// <param name="action">The action.</param>
    public void Apply(AllocatorAction action)
    {
        var i = action.Index;
        switch (action.Kind)
        {
            case AllocatorActionKind.Register: Register(); break;
            case AllocatorActionKind.Publish: Publish(i); break;
            case AllocatorActionKind.RunOut: RunOut(i); break;
            case AllocatorActionKind.Complete: Complete(i); break;
            case AllocatorActionKind.Deregister: Deregister(i); break;
            case AllocatorActionKind.OwnerUp: OwnerUp(); break;
            case AllocatorActionKind.OwnerDown: OwnerDown(); break;
            case AllocatorActionKind.Shutdown: Shutdown(); break;
            case AllocatorActionKind.Wake: Wake(i); break;
            case AllocatorActionKind.Attach: Attach(i); break;
            case AllocatorActionKind.Unit: Unit(i); break;
            case AllocatorActionKind.Boundary: Boundary(i); break;
            case AllocatorActionKind.Abort: Abort(i); break;
            case AllocatorActionKind.Detach: Detach(i); break;
            case AllocatorActionKind.Report: Report(i); break;
            case AllocatorActionKind.Commit: Commit(i); break;
            case AllocatorActionKind.Retire: Retire(i); break;
            default: throw new ArgumentOutOfRangeException(nameof(action));
        }
    }

    /// <summary>Returns a 128-bit hash of the exact allocator state (every view field and scalar).</summary>
    /// <returns>The fingerprint.</returns>
    public UInt128 Fingerprint()
    {
        var a = Allocator;
        var hash = default(StateHasher);
        hash.Add(a.Budget);
        hash.Add(a.Busy);
        hash.Add(a.ActiveOwners);
        hash.Add(a.RunningHelpers);
        hash.Add(a.Stopping ? 1 : 0);
        hash.Add(a.Urgent ? 1 : 0);
        hash.Add(a.DiscardedCharge);
        hash.Add(a.NextTicket);
        hash.Add(a.GrantSeq);
        for (var s = 0; s < a.SlotCount; s++)
        {
            var x = a.GetSlot(s);
            hash.Add(x.Version);
            hash.Add((x.Registered ? 1 : 0) | (x.Eligible ? 2 : 0) | (x.Published ? 4 : 0) | (x.HasWork ? 8 : 0));
            hash.Add(x.Cap);
            hash.Add(x.Generation);
            hash.Add(x.Granted);
            hash.Add(x.Incoming);
            hash.Add(x.Ticket);
            hash.Add(x.CarriedTicket);
            hash.Add(x.Service);
            hash.Add(x.LastGrantSeq);
            hash.Add(x.Charged);
        }

        for (var h = 0; h < a.HelperCount; h++)
        {
            var x = a.GetHelper(h);
            hash.Add((long)x.Status);
            hash.Add(x.Op);
            hash.Add(x.SourceSlot);
            hash.Add(x.SourceVersion);
            hash.Add(x.SourceGeneration);
            hash.Add(x.DestinationSlot);
            hash.Add(x.DestinationVersion);
        }

        return hash.Value;
    }

    /// <summary>
    /// Returns a 128-bit hash of the behavioural state with monotone counters canonicalised: tickets and grant sequence
    /// numbers by rank (new values always exceed every live one, and only their order is compared), versions as the
    /// distance from the slot's current version, generations by rank among the values for the same slot index (new
    /// generations exceed all of them), tokens as the allocator's token minus the model's, and units capped at Q.
    /// Diagnostic counters (charged, discarded) are excluded; the charge of each call is checked locally instead.
    /// </summary>
    /// <returns>The key.</returns>
    public UInt128 CanonicalKey()
    {
        var a = Allocator;
        var r = a.SlotCount;
        Span<WavefrontSlotState> slots = r <= 16 ? stackalloc WavefrontSlotState[r] : new WavefrontSlotState[r];
        Span<WavefrontHelperState> records = _helpers.Length <= 64 ? stackalloc WavefrontHelperState[_helpers.Length] : new WavefrontHelperState[_helpers.Length];
        Span<long> tickets = stackalloc long[2 * r];
        Span<long> seqs = stackalloc long[r];
        int ticketCount = 0, seqCount = 0;
        for (var s = 0; s < r; s++)
        {
            slots[s] = a.GetSlot(s);
            AddNonZero(tickets, ref ticketCount, slots[s].Ticket);
            AddNonZero(tickets, ref ticketCount, slots[s].CarriedTicket);
            AddNonZero(seqs, ref seqCount, slots[s].LastGrantSeq);
        }

        for (var h = 0; h < records.Length; h++)
        {
            records[h] = a.GetHelper(h);
        }

        var ticketRanks = SortUnique(tickets[..ticketCount]);
        var seqRanks = SortUnique(seqs[..seqCount]);
        var genWidth = 4 + (3 * _helpers.Length);
        Span<long> gens = genWidth * r <= 1024 ? stackalloc long[genWidth * r] : new long[genWidth * r];
        Span<int> genCounts = stackalloc int[r];
        for (var s = 0; s < r; s++)
        {
            var row = gens.Slice(s * genWidth, genWidth);
            var c = 0;
            row[c++] = slots[s].Generation;
            row[c++] = _owners[s].NextGen;
            row[c++] = _owners[s].MailGen;
            row[c++] = _jobs[s].Gen;
            for (var h = 0; h < records.Length; h++)
            {
                if (records[h].SourceSlot == s)
                {
                    row[c++] = records[h].SourceGeneration;
                }

                if (_helpers[h].TargetSlot == s)
                {
                    row[c++] = _helpers[h].TargetGen;
                }
            }

            genCounts[s] = SortUnique(row[..c]).Length;
        }

        var hash = default(StateHasher);
        hash.Add(a.Budget);
        hash.Add(a.Busy);
        hash.Add(a.ActiveOwners);
        hash.Add(a.RunningHelpers);
        hash.Add(a.Stopping ? 1 : 0);
        hash.Add(_extraOwners);
        hash.Add(_ownerCount);
        for (var s = 0; s < r; s++)
        {
            var x = slots[s];
            var g = gens.Slice(s * genWidth, genCounts[s]);
            hash.Add((x.Registered ? 1 : 0) | (x.Eligible ? 2 : 0) | (x.Published ? 4 : 0) | (x.HasWork ? 8 : 0));
            hash.Add(x.Cap);
            hash.Add(Rank(g, x.Generation));
            hash.Add(x.Granted);
            hash.Add(x.Incoming);
            hash.Add(Rank(ticketRanks, x.Ticket));
            hash.Add(Rank(ticketRanks, x.CarriedTicket));
            hash.Add(x.Service);
            hash.Add(Rank(seqRanks, x.LastGrantSeq));
            var o = _owners[s];
            hash.Add((o.Registered ? 1 : 0) | (o.Dirty ? 2 : 0) | (o.MailPublished ? 4 : 0));
            hash.Add(Rank(g, o.MailGen));
            hash.Add(Rank(g, o.NextGen));
            var j = _jobs[s];
            hash.Add((j.Open ? 1 : 0) | (j.HasWork ? 2 : 0));
            hash.Add(j.Attached);
            hash.Add(x.Version - j.Version);
            hash.Add(Rank(g, j.Gen));
        }

        for (var h = 0; h < records.Length; h++)
        {
            var x = records[h];
            var m = _helpers[h];
            hash.Add((long)m.Phase);
            hash.Add((long)x.Status);
            hash.Add(x.Op - m.Op);
            hash.Add(x.SourceSlot);
            if (x.SourceSlot >= 0)
            {
                hash.Add(slots[x.SourceSlot].Version - x.SourceVersion);
                hash.Add(Rank(gens.Slice(x.SourceSlot * genWidth, genCounts[x.SourceSlot]), x.SourceGeneration));
            }

            hash.Add(x.DestinationSlot);
            if (x.DestinationSlot >= 0)
            {
                hash.Add(slots[x.DestinationSlot].Version - x.DestinationVersion);
            }

            hash.Add(m.TargetSlot);
            if (m.TargetSlot >= 0)
            {
                hash.Add(slots[m.TargetSlot].Version - m.TargetVersion);
                hash.Add(Rank(gens.Slice(m.TargetSlot * genWidth, genCounts[m.TargetSlot]), m.TargetGen));
            }

            hash.Add(m.JobSlot);
            if (m.JobSlot >= 0)
            {
                hash.Add(slots[m.JobSlot].Version - m.JobVersion);
            }

            hash.Add(m.Pending);
            hash.Add(Math.Min(m.Units, a.Quantum));
        }

        return hash.Value;
    }

    // ---------------------------------------------------------------- invariants

    /// <summary>Checks I1–I9 and the model's consistency with the allocator.</summary>
    public void CheckInvariants()
    {
        var a = Allocator;
        var r = a.SlotCount;
        Span<int> granted = stackalloc int[r];
        Span<int> incoming = stackalloc int[r];
        Span<int> attached = stackalloc int[r];
        granted.Clear();
        incoming.Clear();
        attached.Clear();
        var busy = 0;
        var running = 0;
        for (var h = 0; h < _helpers.Length; h++)
        {
            var x = a.GetHelper(h);
            var m = _helpers[h];
            if (x.Status != WavefrontHelperStatus.Retired)
            {
                running++;
            }

            // I3: one status, and claims that match it.
            switch (x.Status)
            {
                case WavefrontHelperStatus.Parked:
                case WavefrontHelperStatus.Retired:
                case WavefrontHelperStatus.Exited:
                    Assert.Equal(-1, x.SourceSlot);
                    Assert.Equal(-1, x.DestinationSlot);
                    break;
                case WavefrontHelperStatus.Assigned:
                    Assert.InRange(x.SourceSlot, 0, r - 1);
                    Assert.Equal(-1, x.DestinationSlot);
                    break;
                case WavefrontHelperStatus.Migrating:
                    Assert.InRange(x.SourceSlot, 0, r - 1);
                    Assert.InRange(x.DestinationSlot, 0, r - 1);
                    Assert.NotEqual(x.SourceSlot, x.DestinationSlot);
                    break;
                default:
                    Assert.Fail($"helper {h}: status {x.Status}");
                    break;
            }

            if (x.Status is WavefrontHelperStatus.Assigned or WavefrontHelperStatus.Migrating)
            {
                busy++;
                var src = a.GetSlot(x.SourceSlot);
                Assert.True(x.SourceVersion <= src.Version, "a claim never names a future incarnation");
                if (src.Registered && src.Version == x.SourceVersion)
                {
                    granted[x.SourceSlot]++;
                }
            }

            if (x.Status == WavefrontHelperStatus.Migrating)
            {
                var dst = a.GetSlot(x.DestinationSlot);
                Assert.True(x.DestinationVersion <= dst.Version, "a claim never names a future incarnation");
                if (dst.Registered && dst.Version == x.DestinationVersion)
                {
                    incoming[x.DestinationSlot]++;
                }
            }

            // The model's protocol position matches the record.
            var expected = m.Phase switch
            {
                HelperPhase.Idle => x.Status is WavefrontHelperStatus.Parked or WavefrontHelperStatus.Assigned,
                HelperPhase.AttachPending or HelperPhase.Working or HelperPhase.MustDetachReport or HelperPhase.DetachedReport => x.Status == WavefrontHelperStatus.Assigned,
                HelperPhase.MustDetachCommit or HelperPhase.DetachedCommit => x.Status == WavefrontHelperStatus.Migrating,
                HelperPhase.Exited => x.Status == WavefrontHelperStatus.Exited,
                HelperPhase.Retired => x.Status == WavefrontHelperStatus.Retired,
                _ => false,
            };
            Assert.True(expected || h == _applying, $"helper {h}: model {m.Phase}, allocator {x.Status}");

            // I4 and I8: a helper is attached to at most one job, through its live source claim.
            if (m.JobSlot >= 0)
            {
                Assert.True(m.Phase is HelperPhase.Working or HelperPhase.MustDetachReport or HelperPhase.MustDetachCommit, $"helper {h}: attached in {m.Phase}");
                Assert.Equal(m.JobSlot, x.SourceSlot);
                Assert.Equal(m.JobVersion, x.SourceVersion);
                attached[m.JobSlot]++;
            }
            else
            {
                Assert.False(m.Phase is HelperPhase.Working or HelperPhase.MustDetachReport or HelperPhase.MustDetachCommit, $"helper {h}: {m.Phase} without a job");
            }

            if (m.Phase is HelperPhase.Exited or HelperPhase.Retired or HelperPhase.Idle)
            {
                Assert.Equal(0, m.Pending);
            }
        }

        Assert.Equal(busy, a.Busy);
        Assert.Equal(running, a.RunningHelpers);
        Assert.Equal(_ownerCount, a.ActiveOwners);
        Assert.Equal(a.Stopping ? 0 : Math.Clamp(_processors - _ownerCount - _reserved, 0, running), a.Budget);

        var waiting = false;
        for (var s = 0; s < r; s++)
        {
            var x = a.GetSlot(s);
            var o = _owners[s];
            Assert.Equal(o.Registered, x.Registered);
            if (!x.Registered)
            {
                // I5: deregistration zeroes the counters.
                Assert.Equal(0, x.Granted);
                Assert.Equal(0, x.Incoming);
                Assert.Equal(0, x.Ticket);
                Assert.Equal(0, x.CarriedTicket);
                Assert.False(x.Published);
                Assert.Equal(0, attached[s]);
                continue;
            }

            Assert.Equal(o.Version, x.Version);
            Assert.Equal(_caps[s], x.Cap);

            // No transition makes a registered slot ineligible (D20's "ineligible" branch is unreachable).
            Assert.True(x.Eligible, $"slot {s}: registered but ineligible");

            // G5 and the mailbox contract: once the word is absorbed, the slot shows exactly the owner's last word.
            if (!o.Dirty)
            {
                Assert.Equal(o.MailPublished, x.Published);
                if (o.MailPublished)
                {
                    Assert.Equal(o.MailGen, x.Generation);
                }
            }

            // I5: the counters equal their definitions.
            Assert.Equal(granted[s], x.Granted);
            Assert.Equal(incoming[s], x.Incoming);

            // I1: occupancy never exceeds the cap.
            Assert.True(x.Occupancy <= x.Cap, $"slot {s}: occupancy {x.Occupancy} > cap {x.Cap}");

            // I8: helpers attached to the job hold live source claims on it.
            Assert.Equal(_jobs[s].Attached, attached[s]);
            if (attached[s] > 0)
            {
                Assert.Equal(x.Version, _jobs[s].Version);
                Assert.True(_jobs[s].Open, $"slot {s}: helper attached to a closed picture");
                Assert.True(attached[s] <= x.Granted, $"slot {s}: attached {attached[s]} > granted {x.Granted}");
            }

            if (x.Ticket != 0)
            {
                Assert.True(x.Occupancy == 0 && x.Published && x.Eligible, $"slot {s}: ticket held while occupied or unpublished");
            }

            if (x.Eligible && x.Published && x.HasWork && x.Occupancy == 0)
            {
                waiting = true;

                // The premise of G4: a waiting slot holds a place in the order.
                Assert.True(x.Ticket != 0, $"slot {s}: waiting without a ticket");
            }

            if (_ledger is not null)
            {
                var ledger = Inc(s, x.Version);
                Assert.Equal(ledger.Charged, x.Charged);
                Assert.Equal(ledger.Charged + ledger.Lift, x.Service);
            }
        }

        Assert.Equal(a.Stopping || a.Busy > a.Budget || waiting, a.Urgent);
        if (_ledger is not null)
        {
            CheckLedger();
        }
    }

    /// <summary>Checks the ledger identity for every incarnation (I9, G6).</summary>
    private void CheckLedger()
    {
        long discarded = 0;
        foreach (var ((slot, version), ledger) in _ledger!)
        {
            long pending = 0;
            foreach (var m in _helpers)
            {
                if (m.Pending != 0 && m.PendingSlot == slot && m.PendingVersion == version)
                {
                    pending += m.Pending;
                }
            }

            Assert.Equal(ledger.Completed, ledger.Charged + ledger.DiscardedStale + ledger.DiscardedRetire + pending);
            discarded += ledger.DiscardedStale;
        }

        Assert.Equal(discarded, Allocator.DiscardedCharge);
    }

    // ---------------------------------------------------------------- internals

    /// <summary>Throws when a harness action is used out of protocol (a test bug, not an allocator failure).</summary>
    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    /// <summary>Adds a non-zero value.</summary>
    private static void AddNonZero(Span<long> values, ref int count, long value)
    {
        if (value != 0)
        {
            values[count++] = value;
        }
    }

    /// <summary>Sorts and removes duplicates in place.</summary>
    private static Span<long> SortUnique(Span<long> values)
    {
        values.Sort();
        var n = 0;
        for (var i = 0; i < values.Length; i++)
        {
            if (n == 0 || values[n - 1] != values[i])
            {
                values[n++] = values[i];
            }
        }

        return values[..n];
    }

    /// <summary>Returns a value's rank among sorted distinct values, 0 for zero when zero is absent.</summary>
    private static long Rank(ReadOnlySpan<long> sorted, long value)
    {
        if (value == 0)
        {
            return 0;
        }

        var i = sorted.BinarySearch(value);
        Assert.True(i >= 0);
        return i + 1;
    }

    /// <summary>Returns (creating) an incarnation's ledger.</summary>
    private IncarnationLedger Inc(int slot, int version)
    {
        Require(_ledger is not null, "the ledger is not tracked");
        if (!_ledger!.TryGetValue((slot, version), out var ledger))
        {
            ledger = new IncarnationLedger();
            _ledger[(slot, version)] = ledger;
        }

        return ledger;
    }

    /// <summary>Records a completed code row in the helper's pending service, for its current job's incarnation.</summary>
    private void CodeRow(ref HelperModel m)
    {
        Assert.True(m.Pending == 0 || (m.PendingSlot == m.JobSlot && m.PendingVersion == m.JobVersion), "pending service spans two incarnations");
        m.Pending += RowWidth;
        m.PendingSlot = m.JobSlot;
        m.PendingVersion = m.JobVersion;
        if (_ledger is not null)
        {
            Inc(m.JobSlot, m.JobVersion).Completed += RowWidth;
        }
    }

    /// <summary>Detaches a helper from its job.</summary>
    private void JobDetach(int h)
    {
        ref var m = ref _helpers[h];
        _jobs[m.JobSlot].Attached--;
        m.JobSlot = -1;
        m.JobVersion = 0;
    }

    /// <summary>The scheduler's critical-section prologue: sync hasWork from the jobs, then absorb the mailbox.</summary>
    private void Section()
    {
        for (var s = 0; s < _owners.Length; s++)
        {
            var o = _owners[s];
            if (!o.Registered)
            {
                continue;
            }

            var job = _jobs[s];
            var work = job.Version == o.Version && job.Open && job.HasWork;
            if (Allocator.GetSlot(s).HasWork != work)
            {
                Pre();
                Assert.True(Allocator.SetWork(s, o.Version, work));
                Post();
            }
        }

        var n = 0;
        for (var s = 0; s < _owners.Length; s++)
        {
            ref var o = ref _owners[s];
            if (o.Dirty)
            {
                _mail[n++] = new WavefrontSlotMail(s, o.Version, o.MailGen, o.MailPublished);
                o.Dirty = false;
            }
        }

        Pre();
        foreach (var m in _mail.AsSpan(0, n))
        {
            var slot = _pre[m.Slot];
            if (m.Published && slot.Published && slot.Version == m.Version && slot.Generation != m.Generation)
            {
                CoalescedRepublications++;
            }
        }

        Allocator.Absorb(_mail.AsSpan(0, n));
        foreach (var h in Allocator.Wakes)
        {
            // Absorb wakes only helpers it granted, after the whole batch: every grant names the slot's incarnation and
            // the picture current at the end of the transition (I7), never one superseded by mail in the same batch.
            Assert.Equal(WavefrontHelperStatus.Parked, _preHelpers[h].Status);
            Assert.Equal(HelperPhase.Idle, _helpers[h].Phase);
            var x = Allocator.GetHelper(h);
            Assert.Equal(WavefrontHelperStatus.Assigned, x.Status);
            var slot = Allocator.GetSlot(x.SourceSlot);
            Assert.True(slot.Registered && slot.Published);
            Assert.Equal(slot.Version, x.SourceVersion);
            Assert.Equal(slot.Generation, x.SourceGeneration);
        }

        if (_ledger is not null)
        {
            for (var s = 0; s < _owners.Length; s++)
            {
                var post = Allocator.GetSlot(s);
                if (post.Registered && post.Version == _pre[s].Version)
                {
                    Inc(s, post.Version).Lift += post.Service - _pre[s].Service;
                }
            }
        }

        Post();
    }

    /// <summary>Captures the state before an allocator call.</summary>
    private void Pre()
    {
        for (var s = 0; s < _pre.Length; s++)
        {
            _pre[s] = Allocator.GetSlot(s);
        }

        for (var h = 0; h < _preHelpers.Length; h++)
        {
            _preHelpers[h] = Allocator.GetHelper(h);
        }

        _preBusy = Allocator.Busy;
        _preDiscarded = Allocator.DiscardedCharge;
        _preSeq = Allocator.GrantSeq;
        _preNextTicket = Allocator.NextTicket;
    }

    /// <summary>Checks an allocator call against the captured state: the charge it was entitled to, I2, then every invariant.</summary>
    /// <param name="chargeHelper">The helper whose pending service the call carried, or -1.</param>
    private void Post(int chargeHelper = -1)
    {
        Calls++;
        var a = Allocator;
        for (var s = 0; s < _post.Length; s++)
        {
            _post[s] = a.GetSlot(s);
        }

        // I9: the call charges exactly what it carried, to the live source claim, or discards it; nothing else.
        int chargeSlot = -1;
        long charge = 0, discard = 0;
        if (chargeHelper >= 0)
        {
            ref var m = ref _helpers[chargeHelper];
            var record = _preHelpers[chargeHelper];
            var accepted = a.GetHelper(chargeHelper).Op != record.Op;
            if (accepted && m.Pending != 0)
            {
                var src = _pre[record.SourceSlot];
                if (src.Registered && src.Version == record.SourceVersion)
                {
                    chargeSlot = record.SourceSlot;
                    charge = m.Pending;
                    if (_ledger is not null)
                    {
                        Inc(chargeSlot, src.Version).Charged += charge;
                    }
                }
                else
                {
                    discard = m.Pending;
                    if (_ledger is not null)
                    {
                        Inc(m.PendingSlot, m.PendingVersion).DiscardedStale += discard;
                    }
                }
            }

            if (accepted)
            {
                // The helper clears its pending amount once the call is accepted (§5.14).
                m.Pending = 0;
            }
        }

        for (var s = 0; s < _post.Length; s++)
        {
            if (_post[s].Registered && _post[s].Version == _pre[s].Version)
            {
                Assert.Equal(s == chargeSlot ? charge : 0, _post[s].Charged - _pre[s].Charged);
            }
        }

        Assert.Equal(discard, a.DiscardedCharge - _preDiscarded);

        // I2: no call raises busy above the budget, and nothing is granted once stopping.
        if (a.Busy > _preBusy)
        {
            Assert.True(a.Busy <= a.Budget, $"busy rose to {a.Busy} above the budget {a.Budget}");
            Assert.False(a.Stopping, "a grant after shutdown");
        }

        if (a.Stopping)
        {
            for (var s = 0; s < _post.Length; s++)
            {
                Assert.False(_post[s].Registered && _post[s].Version == _pre[s].Version && _post[s].LastGrantSeq != _pre[s].LastGrantSeq, "a grant or reservation after shutdown");
            }
        }

        CheckTicketLifecycle();
        G4?.Observe(_pre, _post, _preSeq, a.GrantSeq);
        CheckInvariants();
    }

    /// <summary>
    /// Checks the ticket lifecycle of the call (revised G4, steps 2–5): an outstanding ticket persists, waiting or carried,
    /// until a grant or reservation consumes it or its incarnation ends; a consumed ticket never reappears; every other
    /// ticket a slot acquires is newly issued at the tail.
    /// </summary>
    private void CheckTicketLifecycle()
    {
        var issued = Allocator.NextTicket;
        Assert.True(issued >= _preNextTicket);
        for (var s = 0; s < _post.Length; s++)
        {
            var pre = _pre[s];
            var post = _post[s];
            var preHeld = pre.Ticket != 0 ? pre.Ticket : pre.CarriedTicket;
            var postHeld = post.Ticket != 0 ? post.Ticket : post.CarriedTicket;
            Assert.False(post.Ticket != 0 && post.CarriedTicket != 0, $"slot {s} holds two tickets");
            var sameIncarnation = post.Registered && pre.Registered && post.Version == pre.Version;
            var granted = sameIncarnation && post.LastGrantSeq != pre.LastGrantSeq;
            var fresh = postHeld > _preNextTicket && postHeld <= issued;
            if (!sameIncarnation || granted || preHeld == 0)
            {
                // A new incarnation, a consumed ticket or no ticket before: only a newly issued ticket, or none.
                Assert.True(postHeld == 0 || fresh, $"slot {s}: ticket {postHeld} is neither new nor its own outstanding ticket (before {preHeld})");
            }
            else
            {
                Assert.True(postHeld == preHeld, $"slot {s}: outstanding ticket {preHeld} replaced by {postHeld} without a grant");
            }

            if (postHeld == 0)
            {
                continue;
            }

            for (var u = s + 1; u < _post.Length; u++)
            {
                var other = _post[u].Ticket != 0 ? _post[u].Ticket : _post[u].CarriedTicket;
                Assert.NotEqual(postHeld, other);
            }
        }
    }

    /// <summary>Carries out an instruction in the helper model, checking that it is legal for the call that returned it.</summary>
    private void Apply(int h, WavefrontInstruction instruction, bool issuing, int previousSlot, bool fromReevaluate)
    {
        _applying = -1;
        ref var m = ref _helpers[h];
        Assert.NotEqual(WavefrontInstructionKind.Rejected, instruction.Kind);
        var record = Allocator.GetHelper(h);
        Assert.Equal(record.Op, instruction.Op);
        m.Op = instruction.Op;
        if (fromReevaluate)
        {
            Assert.True(instruction.Kind is WavefrontInstructionKind.Stay or WavefrontInstructionKind.DetachThenReport or WavefrontInstructionKind.DetachThenCommit, $"Reevaluate returned {instruction.Kind}");
        }
        else
        {
            Assert.True(instruction.Kind is WavefrontInstructionKind.Attach or WavefrontInstructionKind.Park or WavefrontInstructionKind.Exit, $"a detached or parked helper was told {instruction.Kind}");
        }

        switch (instruction.Kind)
        {
            case WavefrontInstructionKind.Park:
                Assert.Equal(WavefrontHelperStatus.Parked, record.Status);
                m.Phase = HelperPhase.Idle;
                m.TargetSlot = -1;
                break;
            case WavefrontInstructionKind.Exit:
                Assert.Equal(WavefrontHelperStatus.Exited, record.Status);
                m.Phase = HelperPhase.Exited;
                m.TargetSlot = -1;
                break;
            case WavefrontInstructionKind.Attach:
                Assert.Equal(WavefrontHelperStatus.Assigned, record.Status);
                Assert.Equal((record.SourceSlot, record.SourceVersion, record.SourceGeneration), (instruction.Slot, instruction.Version, instruction.Generation));
                var slot = Allocator.GetSlot(instruction.Slot);
                if (issuing)
                {
                    // I7: an attach names the slot's current incarnation and picture at the issuing transition.
                    Assert.True(slot.Registered);
                    Assert.Equal(slot.Version, instruction.Version);
                }

                if (slot.Registered && slot.Version == instruction.Version)
                {
                    // No attach instruction, issued or re-delivered to a helper granted while parked, names a superseded picture.
                    Assert.Equal(slot.Generation, instruction.Generation);
                }

                // I6: the attach after a move names the destination, never the job just left.
                Assert.NotEqual(previousSlot, instruction.Slot);
                m.TargetSlot = instruction.Slot;
                m.TargetVersion = instruction.Version;
                m.TargetGen = instruction.Generation;
                m.Phase = HelperPhase.AttachPending;
                break;
            case WavefrontInstructionKind.Stay:
                Assert.Equal(WavefrontHelperStatus.Assigned, record.Status);
                if (instruction.ResetUnits)
                {
                    m.Units = 0;
                }

                break;
            case WavefrontInstructionKind.DetachThenReport:
                Assert.Equal(WavefrontHelperStatus.Assigned, record.Status);
                m.Phase = HelperPhase.MustDetachReport;
                break;
            case WavefrontInstructionKind.DetachThenCommit:
                Assert.Equal(WavefrontHelperStatus.Migrating, record.Status);
                m.Phase = HelperPhase.MustDetachCommit;
                break;
            default:
                Assert.Fail($"unexpected {instruction.Kind}");
                break;
        }

        CheckInvariants();
    }

    /// <summary>Issues stale-token and wrong-status calls for a helper; each must be rejected without any effect.</summary>
    private void Replays(int h)
    {
        if (!InjectReplays)
        {
            return;
        }

        var a = Allocator;
        var before = Fingerprint();
        var record = a.GetHelper(h);
        Span<long> stale = [record.Op - 1, record.Op - 2, record.Op + 1, long.MinValue];
        foreach (var op in stale)
        {
            if (op == record.Op)
            {
                continue;
            }

            Rejected(a.Reevaluate(h, op, 7, 1, true));
            Rejected(a.OnDetached(h, op, 7));
            Rejected(a.OnAttachFailed(h, op));
            Rejected(a.CommitMove(h, op));
        }

        if (record.Status != WavefrontHelperStatus.Assigned)
        {
            Rejected(a.Reevaluate(h, record.Op, 7, 1, true));
            Rejected(a.OnDetached(h, record.Op, 7));
            Rejected(a.OnAttachFailed(h, record.Op));
        }

        if (record.Status != WavefrontHelperStatus.Migrating)
        {
            Rejected(a.CommitMove(h, record.Op));
        }

        if (record.Status == WavefrontHelperStatus.Migrating)
        {
            Rejected(a.OnWake(h));
        }

        Assert.Equal(before, Fingerprint());

        void Rejected(WavefrontInstruction instruction)
        {
            Assert.Equal(WavefrontInstructionKind.Rejected, instruction.Kind);
            Assert.Equal(0, a.Wakes.Length);
            ReplaysRejected++;
        }
    }

    /// <summary>A helper's model state.</summary>
    private struct HelperModel
    {
        /// <summary>The protocol position.</summary>
        public HelperPhase Phase;

        /// <summary>The token from the last instruction.</summary>
        public long Op;

        /// <summary>The attach target's slot, or -1.</summary>
        public int TargetSlot;

        /// <summary>The attach target's version.</summary>
        public int TargetVersion;

        /// <summary>The attach target's generation.</summary>
        public long TargetGen;

        /// <summary>The attached job's slot, or -1.</summary>
        public int JobSlot;

        /// <summary>The attached job's incarnation.</summary>
        public int JobVersion;

        /// <summary>Pending service (helper-local).</summary>
        public long Pending;

        /// <summary>The incarnation the pending service was coded for.</summary>
        public int PendingSlot;

        /// <summary>The pending service's incarnation version.</summary>
        public int PendingVersion;

        /// <summary>Units since the quantum restarted (helper-local).</summary>
        public int Units;

        /// <summary>Gets the initial state.</summary>
        public static HelperModel Initial => new() { TargetSlot = -1, JobSlot = -1, PendingSlot = -1 };
    }

    /// <summary>A slot's current job.</summary>
    private struct JobModel
    {
        /// <summary>The owning incarnation.</summary>
        public int Version;

        /// <summary>The picture generation.</summary>
        public long Gen;

        /// <summary>Whether the picture is open.</summary>
        public bool Open;

        /// <summary>Whether claimable work remains.</summary>
        public bool HasWork;

        /// <summary>Attached helpers.</summary>
        public int Attached;
    }

    /// <summary>A slot's owner.</summary>
    private record struct OwnerModel
    {
        /// <summary>Gets or sets a value indicating whether it is registered.</summary>
        public bool Registered { get; set; }

        /// <summary>Gets or sets its incarnation version.</summary>
        public int Version { get; set; }

        /// <summary>Gets or sets the last generation used at this slot index (monotone across incarnations).</summary>
        public long NextGen { get; set; }

        /// <summary>Gets or sets the mailbox generation.</summary>
        public long MailGen { get; set; }

        /// <summary>Gets or sets the mailbox published bit.</summary>
        public bool MailPublished { get; set; }

        /// <summary>Gets or sets a value indicating whether the dirty bit is set.</summary>
        public bool Dirty { get; set; }
    }

    /// <summary>A 128-bit non-cryptographic hash accumulator.</summary>
    private struct StateHasher
    {
        /// <summary>The first lane.</summary>
        private ulong _a;

        /// <summary>The second lane.</summary>
        private ulong _b;

        /// <summary>Gets the hash.</summary>
        public readonly UInt128 Value => new(Mix(_a ^ 0x9E3779B97F4A7C15), Mix(_b + 0xC2B2AE3D27D4EB4F));

        /// <summary>Adds a value.</summary>
        /// <param name="value">The value.</param>
        public void Add(long value)
        {
            var v = (ulong)value;
            _a = (_a ^ v) * 0x100000001B3UL + 0xCBF29CE484222325UL;
            _b = ulong.RotateLeft(_b + (v * 0x87C37B91114253D5UL), 31) * 0x4CF5AD432745937FUL;
        }

        /// <summary>Finalises a lane.</summary>
        private static ulong Mix(ulong x)
        {
            x ^= x >> 33;
            x *= 0xFF51AFD7ED558CCDUL;
            x ^= x >> 33;
            x *= 0xC4CEB9FE1A85EC53UL;
            return x ^ (x >> 33);
        }
    }
}
