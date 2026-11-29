// The allocation state machine of a process-wide pool of H.264 wavefront helpers shared by every encoder (Phase 8
// Stage 3 design, revision 3, §5.11–§5.14). It decides which session each helper serves, and it is the only authority
// for that decision: a scheduler calls it under one lock and carries out the returned instructions (attach, detach,
// wake) outside the lock. It has no threads, clock, randomness or side effects, so every transition can be driven and
// checked directly. Nothing in production constructs it yet.
//
// A claim is a (slot, version) pair; a slot's version changes whenever it is registered or deregistered, so a claim
// held across a reuse is no longer live and releases nothing on the new incarnation. Helper records are authoritative;
// the per-slot counters (granted, incoming) and the budget count (busy) are caches of them. Every helper-originated
// call carries an operation token and is accepted only in the status it expects, with both checked before anything
// changes, so a stale, replayed or out-of-order call is rejected without effect. A move is two-phase: BeginMove reserves
// the destination while the helper is still attached to its source, and CommitMove, called after the helper detached,
// revalidates the destination and either converts the reservation into a grant or releases it. Service grows only in
// Charge, from completed helper-coded rows that the helper accumulated locally and transferred in an accepted call.
//
// Owner mail (publication) is absorbed by Absorb, which the scheduler calls first in every critical section; keeping it
// separate is what lets a rejected helper call leave the state untouched. Whether a slot's picture still has claimable
// work is an input (SetWork). Transitions allocate nothing.

namespace RTSP.IngestService.Media.Codecs.Video.H264.Encoder;

/// <summary>A pool helper's allocation status.</summary>
internal enum WavefrontHelperStatus : byte
{
    /// <summary>Idle; holds no claim and no budget unit.</summary>
    Parked,

    /// <summary>Holds a grant (its source claim) and a budget unit; attached or about to attach.</summary>
    Assigned,

    /// <summary>Still attached to its source, with a reservation on a destination; holds one budget unit.</summary>
    Migrating,

    /// <summary>Left the pool after a scheduler fault; terminal.</summary>
    Retired,

    /// <summary>Left the pool at shutdown; terminal.</summary>
    Exited,
}

/// <summary>What a helper must do after an allocator call.</summary>
internal enum WavefrontInstructionKind : byte
{
    /// <summary>The call was stale, replayed or out of order; nothing changed.</summary>
    Rejected,

    /// <summary>Wait until woken.</summary>
    Park,

    /// <summary>Leave the pool.</summary>
    Exit,

    /// <summary>Attach to the named slot's picture with <c>TryAttach(generation, cap)</c>.</summary>
    Attach,

    /// <summary>Keep working on the current picture.</summary>
    Stay,

    /// <summary>Detach from the current picture, then call <see cref="WavefrontAllocator.OnDetached"/>.</summary>
    DetachThenReport,

    /// <summary>Detach from the current picture, then call <see cref="WavefrontAllocator.CommitMove"/>.</summary>
    DetachThenCommit,
}

/// <summary>A slot's registration result.</summary>
internal enum WavefrontRegistrationOutcome : byte
{
    /// <summary>The slot was registered.</summary>
    Registered,

    /// <summary>The scheduler is stopping.</summary>
    Stopping,

    /// <summary>Every slot is registered.</summary>
    RegistryFull,
}

/// <summary>An instruction to a helper.</summary>
/// <param name="Kind">What to do.</param>
/// <param name="Op">The operation token the helper presents on its next call.</param>
/// <param name="Slot">For <see cref="WavefrontInstructionKind.Attach"/>: the slot; otherwise -1.</param>
/// <param name="Version">For <see cref="WavefrontInstructionKind.Attach"/>: the slot version.</param>
/// <param name="Generation">For <see cref="WavefrontInstructionKind.Attach"/>: the picture generation.</param>
/// <param name="ResetUnits">For <see cref="WavefrontInstructionKind.Stay"/>: whether the helper restarts its quantum.</param>
internal readonly record struct WavefrontInstruction(WavefrontInstructionKind Kind, long Op, int Slot, int Version, long Generation, bool ResetUnits);

/// <summary>A slot's mailbox word as read by the scheduler.</summary>
/// <remarks>
/// The owner of one incarnation publishes its pictures one at a time with strictly increasing generations, and publishes
/// a picture only after the previous one completed. A word that names the live incarnation and a newer generation than
/// a published picture therefore implies that picture's completion: it is a continuation of the same incarnation, never
/// an unrelated arrival. Words naming another incarnation are ignored.
/// </remarks>
/// <param name="Slot">The slot.</param>
/// <param name="Version">The incarnation version the owner registered with.</param>
/// <param name="Generation">The picture generation.</param>
/// <param name="Published">Whether that picture is published.</param>
internal readonly record struct WavefrontSlotMail(int Slot, int Version, long Generation, bool Published);

/// <summary>A slot registration result.</summary>
/// <param name="Outcome">The outcome.</param>
/// <param name="Slot">The slot, or -1.</param>
/// <param name="Version">The slot version, or 0.</param>
internal readonly record struct WavefrontSlotRegistration(WavefrontRegistrationOutcome Outcome, int Slot, int Version);

/// <summary>A read-only view of a slot.</summary>
/// <param name="Version">The incarnation version.</param>
/// <param name="Registered">Whether an encoder holds the slot.</param>
/// <param name="Eligible">Whether the encoder is eligible for helpers.</param>
/// <param name="Cap">The most helpers the slot may hold.</param>
/// <param name="Published">Whether a picture is published.</param>
/// <param name="Generation">The latest absorbed picture generation.</param>
/// <param name="Granted">Helpers whose source claim is this incarnation.</param>
/// <param name="Incoming">Migrations reserved on this incarnation.</param>
/// <param name="Ticket">The FIFO wait ticket, or 0.</param>
/// <param name="CarriedTicket">The ticket carried across an unpublish, or 0.</param>
/// <param name="Service">Attained service in helper-coded macroblocks.</param>
/// <param name="LastGrantSeq">The sequence number of the latest grant or reservation.</param>
/// <param name="HasWork">The claimable-work input.</param>
/// <param name="Charged">Macroblocks charged by <c>Charge</c> to this incarnation (diagnostic; decisions never read it).</param>
internal readonly record struct WavefrontSlotState(
    int Version,
    bool Registered,
    bool Eligible,
    int Cap,
    bool Published,
    long Generation,
    int Granted,
    int Incoming,
    long Ticket,
    long CarriedTicket,
    long Service,
    long LastGrantSeq,
    bool HasWork,
    long Charged)
{
    /// <summary>Gets the occupancy: grants plus incoming reservations.</summary>
    public int Occupancy => Granted + Incoming;
}

/// <summary>A read-only view of a helper record.</summary>
/// <param name="Status">The status.</param>
/// <param name="Op">The expected operation token.</param>
/// <param name="SourceSlot">The source claim's slot, or -1.</param>
/// <param name="SourceVersion">The source claim's version.</param>
/// <param name="SourceGeneration">The picture generation granted.</param>
/// <param name="DestinationSlot">The destination claim's slot, or -1.</param>
/// <param name="DestinationVersion">The destination claim's version.</param>
internal readonly record struct WavefrontHelperState(
    WavefrontHelperStatus Status,
    long Op,
    int SourceSlot,
    int SourceVersion,
    long SourceGeneration,
    int DestinationSlot,
    int DestinationVersion);

/// <summary>The deterministic allocation state machine of the shared wavefront helper pool.</summary>
internal sealed class WavefrontAllocator
{
    /// <summary>The most helpers a pool may have.</summary>
    public const int MaxHelpers = 63;

    /// <summary>The slots.</summary>
    private readonly Slot[] _slots;

    /// <summary>The helper records.</summary>
    private readonly Helper[] _helpers;

    /// <summary>The helpers the last call asks the scheduler to wake.</summary>
    private readonly int[] _wakes;

    /// <summary>The logical processor count the budget is computed from.</summary>
    private readonly int _processorCount;

    /// <summary>Processors left to the rest of the service.</summary>
    private readonly int _reservedProcessors;

    /// <summary>The number of wakes the last call produced.</summary>
    private int _wakeCount;

    /// <summary>Helpers holding a budget unit (Assigned or Migrating).</summary>
    private int _busy;

    /// <summary>Registered owners, eligible or not.</summary>
    private int _activeOwners;

    /// <summary>The helper concurrency budget H.</summary>
    private int _budget;

    /// <summary>Helpers not retired.</summary>
    private int _runningHelpers;

    /// <summary>The last FIFO ticket issued.</summary>
    private long _nextTicket;

    /// <summary>The last grant sequence number issued.</summary>
    private long _grantSeq;

    /// <summary>Whether the scheduler is stopping.</summary>
    private bool _stopping;

    /// <summary>Whether helpers must take the lock at their next unit boundary.</summary>
    private bool _urgent;

    /// <summary>Macroblocks reported for incarnations that had ended, never charged (diagnostic).</summary>
    private long _discardedCharge;

    /// <summary>Initializes a new instance of the <see cref="WavefrontAllocator"/> class.</summary>
    /// <param name="slotCount">The slot registry size.</param>
    /// <param name="helperCount">The helper threads, 1 to <see cref="MaxHelpers"/>.</param>
    /// <param name="processorCount">The logical processor count.</param>
    /// <param name="reservedProcessors">Processors left to the rest of the service.</param>
    /// <param name="quantum">The units a helper completes before it may rotate to a waiting slot.</param>
    public WavefrontAllocator(int slotCount, int helperCount, int processorCount, int reservedProcessors, int quantum)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(slotCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(helperCount);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(helperCount, MaxHelpers);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(processorCount);
        ArgumentOutOfRangeException.ThrowIfNegative(reservedProcessors);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(quantum);
        _slots = new Slot[slotCount];
        _helpers = new Helper[helperCount];
        _wakes = new int[helperCount];
        _processorCount = processorCount;
        _reservedProcessors = reservedProcessors;
        Quantum = quantum;
        for (var h = 0; h < helperCount; h++)
        {
            _helpers[h] = new Helper { SrcSlot = -1, DstSlot = -1 };
        }

        _runningHelpers = helperCount;
        RecomputeBudget();
        RecomputeUrgent();
    }

    /// <summary>Gets the slot registry size.</summary>
    public int SlotCount => _slots.Length;

    /// <summary>Gets the helper count.</summary>
    public int HelperCount => _helpers.Length;

    /// <summary>Gets the quantum Q.</summary>
    public int Quantum { get; }

    /// <summary>Gets the helper concurrency budget H.</summary>
    public int Budget => _budget;

    /// <summary>Gets the helpers holding a budget unit.</summary>
    public int Busy => _busy;

    /// <summary>Gets the registered owners.</summary>
    public int ActiveOwners => _activeOwners;

    /// <summary>Gets the helpers not retired.</summary>
    public int RunningHelpers => _runningHelpers;

    /// <summary>Gets whether the scheduler is stopping.</summary>
    public bool Stopping => _stopping;

    /// <summary>Gets the allocator's part of the urgent flag: stopping, a budget excess or a waiting slot. The scheduler adds unabsorbed mail.</summary>
    public bool Urgent => _urgent;

    /// <summary>Gets the macroblocks reported for ended incarnations and discarded.</summary>
    public long DiscardedCharge => _discardedCharge;

    /// <summary>Gets the last FIFO ticket issued.</summary>
    public long NextTicket => _nextTicket;

    /// <summary>Gets the last grant sequence number issued.</summary>
    public long GrantSeq => _grantSeq;

    /// <summary>Gets the helpers the last call asks the scheduler to wake.</summary>
    public ReadOnlySpan<int> Wakes => _wakes.AsSpan(0, _wakeCount);

    /// <summary>Returns a view of a slot.</summary>
    /// <param name="slot">The slot.</param>
    /// <returns>The view.</returns>
    public WavefrontSlotState GetSlot(int slot)
    {
        ref readonly var x = ref _slots[slot];
        return new WavefrontSlotState(x.Version, x.Registered, x.Eligible, x.Cap, x.Published, x.Gen, x.Granted, x.Incoming, x.Ticket, x.CarriedTicket, x.Service, x.LastGrantSeq, x.HasWork, x.Charged);
    }

    /// <summary>Returns a view of a helper record.</summary>
    /// <param name="helper">The helper.</param>
    /// <returns>The view.</returns>
    public WavefrontHelperState GetHelper(int helper)
    {
        ref readonly var x = ref _helpers[helper];
        return new WavefrontHelperState(x.Status, x.Op, x.SrcSlot, x.SrcVersion, x.SrcGen, x.DstSlot, x.DstVersion);
    }

    /// <summary>Returns a copy with identical state, for deterministic state exploration.</summary>
    /// <returns>The copy.</returns>
    public WavefrontAllocator Clone()
    {
        var copy = new WavefrontAllocator(_slots.Length, _helpers.Length, _processorCount, _reservedProcessors, Quantum);
        Array.Copy(_slots, copy._slots, _slots.Length);
        Array.Copy(_helpers, copy._helpers, _helpers.Length);
        Array.Copy(_wakes, copy._wakes, _wakes.Length);
        copy._wakeCount = _wakeCount;
        copy._busy = _busy;
        copy._activeOwners = _activeOwners;
        copy._budget = _budget;
        copy._runningHelpers = _runningHelpers;
        copy._nextTicket = _nextTicket;
        copy._grantSeq = _grantSeq;
        copy._stopping = _stopping;
        copy._urgent = _urgent;
        copy._discardedCharge = _discardedCharge;
        return copy;
    }

    /// <summary>Absorbs owner mail; the scheduler calls it first in every critical section.</summary>
    /// <param name="mail">The mailbox words of the dirty slots, in ascending slot order.</param>
    public void Absorb(ReadOnlySpan<WavefrontSlotMail> mail)
    {
        var previous = -1;
        foreach (var m in mail)
        {
            if ((uint)m.Slot >= (uint)_slots.Length || m.Slot <= previous)
            {
                throw new ArgumentException("Mail must name distinct slots in ascending order.", nameof(mail));
            }

            previous = m.Slot;
        }

        _wakeCount = 0;
        var published = false;
        foreach (var m in mail)
        {
            ref var s = ref _slots[m.Slot];
            if (!s.Registered || m.Version != s.Version || m.Generation < s.Gen)
            {
                continue;
            }

            // A newer generation over a published picture is that picture's unpublish and the next word coalesced: apply
            // both, so the outcome equals separate absorption (the waiting ticket is carried and restored, not re-issued).
            if (s.Published && m.Generation != s.Gen)
            {
                Unpublish(m.Slot);
            }

            if (m.Published && !s.Published)
            {
                Publish(m.Slot, m.Generation);
                published = true;
            }
            else if (!m.Published && s.Published)
            {
                Unpublish(m.Slot);
            }
        }

        // Publication grants parked helpers once, after the whole batch, so no grant names a generation that later mail
        // in the same batch supersedes.
        if (published)
        {
            GrantParked();
        }

        RecomputeUrgent();
    }

    /// <summary>Registers an owner (every encoder, eligible or not) for the concurrency budget.</summary>
    /// <returns>False if the scheduler is stopping.</returns>
    public bool RegisterOwner()
    {
        _wakeCount = 0;
        if (_stopping)
        {
            return false;
        }

        _activeOwners++;
        RecomputeBudget();
        RecomputeUrgent();
        return true;
    }

    /// <summary>Deregisters an owner.</summary>
    /// <returns>False if no owner is registered.</returns>
    public bool DeregisterOwner()
    {
        _wakeCount = 0;
        if (_activeOwners == 0)
        {
            return false;
        }

        _activeOwners--;
        RecomputeBudget();
        RecomputeUrgent();
        return true;
    }

    /// <summary>Registers an eligible encoder's slot, after its memory reservation succeeded.</summary>
    /// <param name="cap">The most helpers the slot may hold.</param>
    /// <returns>The registration.</returns>
    public WavefrontSlotRegistration RegisterSlot(int cap)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cap);
        _wakeCount = 0;
        if (_stopping)
        {
            return new WavefrontSlotRegistration(WavefrontRegistrationOutcome.Stopping, -1, 0);
        }

        var index = -1;
        for (var i = 0; i < _slots.Length; i++)
        {
            if (!_slots[i].Registered)
            {
                index = i;
                break;
            }
        }

        if (index < 0)
        {
            return new WavefrontSlotRegistration(WavefrontRegistrationOutcome.RegistryFull, -1, 0);
        }

        var service = MinServiceOverPublished(-1);
        ref var s = ref _slots[index];
        s = new Slot { Version = s.Version + 1, Registered = true, Eligible = true, Cap = cap, Service = service };
        RecomputeUrgent();
        return new WavefrontSlotRegistration(WavefrontRegistrationOutcome.Registered, index, s.Version);
    }

    /// <summary>Deregisters a slot; its picture is closed with no helper attached.</summary>
    /// <param name="slot">The slot.</param>
    /// <param name="version">The version returned at registration.</param>
    /// <returns>False if that incarnation is not live.</returns>
    public bool DeregisterSlot(int slot, int version)
    {
        _wakeCount = 0;
        if (!IsLive(slot, version))
        {
            return false;
        }

        // Helpers still holding claims on (slot, version) keep their status and budget unit; their claims are no longer
        // live, so their next transition releases nothing here and charges nothing.
        _slots[slot] = new Slot { Version = version + 1 };
        RecomputeUrgent();
        return true;
    }

    /// <summary>Sets whether a slot's picture has claimable work (an input, read live from the job by the scheduler).</summary>
    /// <param name="slot">The slot.</param>
    /// <param name="version">The slot version.</param>
    /// <param name="hasWork">Whether a band, code row or open deblock row remains claimable.</param>
    /// <returns>False if that incarnation is not live.</returns>
    public bool SetWork(int slot, int version, bool hasWork)
    {
        _wakeCount = 0;
        if (!IsLive(slot, version))
        {
            return false;
        }

        _slots[slot].HasWork = hasWork;
        RecomputeUrgent();
        return true;
    }

    /// <summary>A parked helper woke, by a targeted wake or its timeout.</summary>
    /// <param name="helper">The helper.</param>
    /// <returns>The instruction.</returns>
    public WavefrontInstruction OnWake(int helper)
    {
        _wakeCount = 0;
        ref var h = ref _helpers[helper];
        if (h.Status == WavefrontHelperStatus.Assigned)
        {
            // Granted while parked. The grant is to the incarnation; the attach names its current picture, which may have
            // been republished since the grant.
            if (IsLive(h.SrcSlot, h.SrcVersion))
            {
                h.SrcGen = _slots[h.SrcSlot].Gen;
            }

            return AttachInstruction(ref h);
        }

        if (h.Status != WavefrontHelperStatus.Parked)
        {
            return Rejected;
        }

        var result = Select(helper);
        RecomputeUrgent();
        return result;
    }

    /// <summary>The helper's <c>TryAttach</c> was refused (closed, generation mismatch or cap); it is not attached.</summary>
    /// <param name="helper">The helper.</param>
    /// <param name="op">The operation token.</param>
    /// <returns>The instruction.</returns>
    public WavefrontInstruction OnAttachFailed(int helper, long op)
    {
        _wakeCount = 0;
        if (!Accept(helper, op, WavefrontHelperStatus.Assigned))
        {
            return Rejected;
        }

        ReleaseAll(helper);
        var result = Select(helper);
        RecomputeUrgent();
        return result;
    }

    /// <summary>The helper reached a unit boundary and took the lock (urgent, quantum reached or no claimable work).</summary>
    /// <param name="helper">The helper.</param>
    /// <param name="op">The operation token.</param>
    /// <param name="delta">The helper's pending service: macroblocks of code rows it completed since its last accepted report.</param>
    /// <param name="units">Units completed since the quantum restarted.</param>
    /// <param name="jobHasWork">Whether its picture has claimable work.</param>
    /// <returns>The instruction; on any result but <see cref="WavefrontInstructionKind.Rejected"/> the pending service was transferred.</returns>
    public WavefrontInstruction Reevaluate(int helper, long op, long delta, int units, bool jobHasWork)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(delta);
        ArgumentOutOfRangeException.ThrowIfNegative(units);
        _wakeCount = 0;
        if (!Accept(helper, op, WavefrontHelperStatus.Assigned))
        {
            return Rejected;
        }

        ref var h = ref _helpers[helper];
        Charge(h.SrcSlot, h.SrcVersion, delta);
        var s = h.SrcSlot;
        WavefrontInstruction result;
        if (_stopping
            || !IsLive(s, h.SrcVersion)
            || !_slots[s].Published
            || _slots[s].Gen != h.SrcGen
            || !jobHasWork
            || (_busy > _budget && Occupancy(s) == MaxOccupancy()))
        {
            result = Instruction(WavefrontInstructionKind.DetachThenReport, h.Op);
        }
        else
        {
            var t = ArgMin(s);
            if (t >= 0 && (Occupancy(t) <= Occupancy(s) - 2 || (Occupancy(t) == 0 && units >= Quantum)))
            {
                result = BeginMove(helper, t);
            }
            else
            {
                result = new WavefrontInstruction(WavefrontInstructionKind.Stay, h.Op, -1, 0, 0, units >= Quantum);
            }
        }

        RecomputeUrgent();
        return result;
    }

    /// <summary>A migrating helper detached from its source; revalidates the destination and commits or aborts the move.</summary>
    /// <param name="helper">The helper.</param>
    /// <param name="op">The operation token.</param>
    /// <returns>The instruction.</returns>
    public WavefrontInstruction CommitMove(int helper, long op)
    {
        _wakeCount = 0;
        if (!Accept(helper, op, WavefrontHelperStatus.Migrating))
        {
            return Rejected;
        }

        ReleaseSrc(helper);
        ref var h = ref _helpers[helper];
        var t = h.DstSlot;
        WavefrontInstruction result;
        if (!_stopping
            && IsLive(t, h.DstVersion)
            && _slots[t].Eligible
            && _slots[t].Published
            && _slots[t].HasWork
            && _busy <= _budget)
        {
            ref var d = ref _slots[t];
            d.Incoming--;
            d.Granted++;
            h.Status = WavefrontHelperStatus.Assigned;
            h.SrcSlot = t;
            h.SrcVersion = h.DstVersion;
            h.SrcGen = d.Gen;
            h.DstSlot = -1;
            h.DstVersion = 0;
            result = AttachInstruction(ref h);
        }
        else
        {
            ReleaseDst(helper);
            _busy--;
            h.Status = WavefrontHelperStatus.Parked;
            result = Select(helper);
        }

        RecomputeUrgent();
        return result;
    }

    /// <summary>The helper detached without migrating: after <see cref="WavefrontInstructionKind.DetachThenReport"/>, or after leaving a picture on abort, cancellation or an exception.</summary>
    /// <param name="helper">The helper.</param>
    /// <param name="op">The operation token.</param>
    /// <param name="delta">Macroblocks of code rows completed since the last accepted report.</param>
    /// <returns>The instruction; on any result but <see cref="WavefrontInstructionKind.Rejected"/> the pending service was transferred.</returns>
    public WavefrontInstruction OnDetached(int helper, long op, long delta)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(delta);
        _wakeCount = 0;
        if (!Accept(helper, op, WavefrontHelperStatus.Assigned))
        {
            return Rejected;
        }

        ref var h = ref _helpers[helper];
        Charge(h.SrcSlot, h.SrcVersion, delta);
        ReleaseAll(helper);
        var result = Select(helper);
        RecomputeUrgent();
        return result;
    }

    /// <summary>Retires a helper after a scheduler fault outside a job; it has already detached if it was attached. Its pending service is discarded.</summary>
    /// <param name="helper">The helper.</param>
    /// <returns>False if the helper already retired or exited.</returns>
    public bool Retire(int helper)
    {
        _wakeCount = 0;
        ref var h = ref _helpers[helper];
        if (h.Status is WavefrontHelperStatus.Retired or WavefrontHelperStatus.Exited)
        {
            return false;
        }

        ReleaseAll(helper);
        h.Status = WavefrontHelperStatus.Retired;
        _runningHelpers--;
        RecomputeBudget();
        RecomputeUrgent();
        return true;
    }

    /// <summary>Stops the scheduler: no further grants or commits; every helper that has not left the pool is woken.</summary>
    public void Shutdown()
    {
        _wakeCount = 0;
        _stopping = true;
        RecomputeBudget();
        for (var h = 0; h < _helpers.Length; h++)
        {
            if (_helpers[h].Status is not (WavefrontHelperStatus.Retired or WavefrontHelperStatus.Exited))
            {
                _wakes[_wakeCount++] = h;
            }
        }

        RecomputeUrgent();
    }

    /// <summary>Gets the rejection instruction.</summary>
    private static WavefrontInstruction Rejected => new(WavefrontInstructionKind.Rejected, 0, -1, 0, 0, false);

    /// <summary>Returns an instruction without a slot.</summary>
    private static WavefrontInstruction Instruction(WavefrontInstructionKind kind, long op) => new(kind, op, -1, 0, 0, false);

    /// <summary>Returns the attach instruction for an assigned helper's source claim.</summary>
    private static WavefrontInstruction AttachInstruction(ref Helper h) => new(WavefrontInstructionKind.Attach, h.Op, h.SrcSlot, h.SrcVersion, h.SrcGen, false);

    /// <summary>Accepts a helper call: the token and status must match; checked before anything changes.</summary>
    private bool Accept(int helper, long op, WavefrontHelperStatus expected)
    {
        ref var h = ref _helpers[helper];
        if (h.Status != expected || op != h.Op)
        {
            return false;
        }

        h.Op++;
        return true;
    }

    /// <summary>Returns whether a claim is live.</summary>
    private bool IsLive(int slot, int version) => (uint)slot < (uint)_slots.Length && _slots[slot].Registered && _slots[slot].Version == version;

    /// <summary>The only place service grows from helper work.</summary>
    private void Charge(int slot, int version, long delta)
    {
        if (delta == 0)
        {
            return;
        }

        if (IsLive(slot, version))
        {
            _slots[slot].Service += delta;
            _slots[slot].Charged += delta;
        }
        else
        {
            _discardedCharge += delta;
        }
    }

    /// <summary>Releases the helper's source claim.</summary>
    private void ReleaseSrc(int helper)
    {
        ref var h = ref _helpers[helper];
        var slot = h.SrcSlot;
        var version = h.SrcVersion;
        h.SrcSlot = -1;
        h.SrcVersion = 0;
        h.SrcGen = 0;
        if (IsLive(slot, version))
        {
            _slots[slot].Granted--;
            AfterRelease(slot);
        }
    }

    /// <summary>Releases the helper's destination reservation.</summary>
    private void ReleaseDst(int helper)
    {
        ref var h = ref _helpers[helper];
        var slot = h.DstSlot;
        var version = h.DstVersion;
        h.DstSlot = -1;
        h.DstVersion = 0;
        if (IsLive(slot, version))
        {
            _slots[slot].Incoming--;
            AfterRelease(slot);
        }
    }

    /// <summary>Releases every claim and the budget unit, each exactly once, and parks the helper.</summary>
    private void ReleaseAll(int helper)
    {
        ref var h = ref _helpers[helper];
        if (h.Status == WavefrontHelperStatus.Assigned)
        {
            ReleaseSrc(helper);
            _busy--;
        }
        else if (h.Status == WavefrontHelperStatus.Migrating)
        {
            ReleaseSrc(helper);
            ReleaseDst(helper);
            _busy--;
        }

        h.Status = WavefrontHelperStatus.Parked;
    }

    /// <summary>Gives a slot that lost its last helper a place in the wait order.</summary>
    private void AfterRelease(int slot)
    {
        ref var s = ref _slots[slot];
        if (s.Granted + s.Incoming == 0 && s.Published && s.Eligible && s.Ticket == 0)
        {
            s.Ticket = ++_nextTicket;
        }
    }

    /// <summary>Records that a slot was granted or reserved.</summary>
    private void TakeTurn(int slot)
    {
        ref var s = ref _slots[slot];
        s.Ticket = 0;
        s.CarriedTicket = 0;
        s.LastGrantSeq = ++_grantSeq;
    }

    /// <summary>Absorbs a publication.</summary>
    private void Publish(int slot, long generation)
    {
        var min = MinServiceOverPublished(slot);
        ref var s = ref _slots[slot];
        s.Published = true;
        s.Gen = generation;
        s.Service = Math.Max(s.Service, min);
        if (s.Granted + s.Incoming == 0)
        {
            s.Ticket = s.CarriedTicket != 0 ? s.CarriedTicket : ++_nextTicket;
            s.CarriedTicket = 0;
        }
    }

    /// <summary>Absorbs a picture completion.</summary>
    private void Unpublish(int slot)
    {
        ref var s = ref _slots[slot];
        s.Published = false;
        if (s.Granted + s.Incoming == 0 && s.Ticket != 0)
        {
            s.CarriedTicket = s.Ticket;
        }

        s.Ticket = 0;
    }

    /// <summary>Decides for a parked helper: a grant, park or exit.</summary>
    private WavefrontInstruction Select(int helper)
    {
        ref var h = ref _helpers[helper];
        if (_stopping)
        {
            h.Status = WavefrontHelperStatus.Exited;
            return Instruction(WavefrontInstructionKind.Exit, h.Op);
        }

        if (_busy >= _budget)
        {
            return Instruction(WavefrontInstructionKind.Park, h.Op);
        }

        var t = ArgMin(-1);
        return t < 0 ? Instruction(WavefrontInstructionKind.Park, h.Op) : Grant(helper, t);
    }

    /// <summary>Grants a parked helper to an eligible slot within the budget.</summary>
    private WavefrontInstruction Grant(int helper, int slot)
    {
        _busy++;
        _slots[slot].Granted++;
        TakeTurn(slot);
        ref var h = ref _helpers[helper];
        h.Status = WavefrontHelperStatus.Assigned;
        h.SrcSlot = slot;
        h.SrcVersion = _slots[slot].Version;
        h.SrcGen = _slots[slot].Gen;
        h.DstSlot = -1;
        h.DstVersion = 0;
        h.Op++;
        return AttachInstruction(ref h);
    }

    /// <summary>Grants as many parked helpers as the budget and the eligible slots allow, and asks for them to be woken.</summary>
    private void GrantParked()
    {
        for (var h = 0; h < _helpers.Length; h++)
        {
            if (_helpers[h].Status != WavefrontHelperStatus.Parked)
            {
                continue;
            }

            if (_busy >= _budget)
            {
                break;
            }

            var t = ArgMin(-1);
            if (t < 0)
            {
                break;
            }

            Grant(h, t);
            _wakes[_wakeCount++] = h;
        }
    }

    /// <summary>Phase one of a move: reserves the destination while the helper is still attached to its source.</summary>
    private WavefrontInstruction BeginMove(int helper, int slot)
    {
        _slots[slot].Incoming++;
        TakeTurn(slot);
        ref var h = ref _helpers[helper];
        h.Status = WavefrontHelperStatus.Migrating;
        h.DstSlot = slot;
        h.DstVersion = _slots[slot].Version;
        return Instruction(WavefrontInstructionKind.DetachThenCommit, h.Op);
    }

    /// <summary>Recomputes the helper concurrency budget; it stays 0 once stopping.</summary>
    private void RecomputeBudget() =>
        _budget = _stopping ? 0 : Math.Clamp(_processorCount - _activeOwners - _reservedProcessors, 0, _runningHelpers);

    /// <summary>Recomputes the allocator's part of the urgent flag.</summary>
    private void RecomputeUrgent()
    {
        var urgent = _stopping || _busy > _budget;
        for (var s = 0; !urgent && s < _slots.Length; s++)
        {
            urgent = Occupancy(s) == 0 && IsEligible(s);
        }

        _urgent = urgent;
    }

    /// <summary>Returns a slot's occupancy.</summary>
    private int Occupancy(int slot) => _slots[slot].Granted + _slots[slot].Incoming;

    /// <summary>Returns whether a slot may be granted a helper.</summary>
    private bool IsEligible(int slot)
    {
        ref readonly var s = ref _slots[slot];
        return s.Registered && s.Eligible && s.Published && s.Granted + s.Incoming < s.Cap && s.HasWork;
    }

    /// <summary>Returns whether slot a's key precedes slot b's: (occupancy, ticket or +∞, service, last grant, index).</summary>
    private bool Precedes(int a, int b)
    {
        ref readonly var x = ref _slots[a];
        ref readonly var y = ref _slots[b];
        var ox = x.Granted + x.Incoming;
        var oy = y.Granted + y.Incoming;
        if (ox != oy)
        {
            return ox < oy;
        }

        var tx = ox == 0 ? x.Ticket : long.MaxValue;
        var ty = oy == 0 ? y.Ticket : long.MaxValue;
        if (tx != ty)
        {
            return tx < ty;
        }

        if (x.Service != y.Service)
        {
            return x.Service < y.Service;
        }

        return x.LastGrantSeq != y.LastGrantSeq ? x.LastGrantSeq < y.LastGrantSeq : a < b;
    }

    /// <summary>Returns the eligible slot with the smallest key, other than <paramref name="excluded"/>, or -1.</summary>
    private int ArgMin(int excluded)
    {
        var best = -1;
        for (var s = 0; s < _slots.Length; s++)
        {
            if (s != excluded && IsEligible(s) && (best < 0 || Precedes(s, best)))
            {
                best = s;
            }
        }

        return best;
    }

    /// <summary>Returns the largest occupancy of a registered slot.</summary>
    private int MaxOccupancy()
    {
        var max = 0;
        for (var s = 0; s < _slots.Length; s++)
        {
            if (_slots[s].Registered)
            {
                max = Math.Max(max, Occupancy(s));
            }
        }

        return max;
    }

    /// <summary>Returns the smallest service of a published slot other than <paramref name="excluded"/>, or 0 if none.</summary>
    private long MinServiceOverPublished(int excluded)
    {
        var min = long.MaxValue;
        for (var s = 0; s < _slots.Length; s++)
        {
            if (s != excluded && _slots[s].Registered && _slots[s].Published)
            {
                min = Math.Min(min, _slots[s].Service);
            }
        }

        return min == long.MaxValue ? 0 : min;
    }

    /// <summary>A slot.</summary>
    private struct Slot
    {
        /// <summary>The incarnation version.</summary>
        public int Version;

        /// <summary>Whether an encoder holds the slot.</summary>
        public bool Registered;

        /// <summary>Whether the encoder is eligible.</summary>
        public bool Eligible;

        /// <summary>The cap.</summary>
        public int Cap;

        /// <summary>Whether a picture is published.</summary>
        public bool Published;

        /// <summary>The latest absorbed generation.</summary>
        public long Gen;

        /// <summary>Live source claims.</summary>
        public int Granted;

        /// <summary>Live destination reservations.</summary>
        public int Incoming;

        /// <summary>The FIFO ticket, or 0.</summary>
        public long Ticket;

        /// <summary>The carried ticket, or 0.</summary>
        public long CarriedTicket;

        /// <summary>Attained service.</summary>
        public long Service;

        /// <summary>The latest grant sequence number.</summary>
        public long LastGrantSeq;

        /// <summary>The claimable-work input.</summary>
        public bool HasWork;

        /// <summary>Macroblocks charged to this incarnation (diagnostic).</summary>
        public long Charged;
    }

    /// <summary>A helper record.</summary>
    private struct Helper
    {
        /// <summary>The status.</summary>
        public WavefrontHelperStatus Status;

        /// <summary>The expected operation token.</summary>
        public long Op;

        /// <summary>The source claim's slot, or -1.</summary>
        public int SrcSlot;

        /// <summary>The source claim's version.</summary>
        public int SrcVersion;

        /// <summary>The granted generation.</summary>
        public long SrcGen;

        /// <summary>The destination claim's slot, or -1.</summary>
        public int DstSlot;

        /// <summary>The destination claim's version.</summary>
        public int DstVersion;
    }
}
