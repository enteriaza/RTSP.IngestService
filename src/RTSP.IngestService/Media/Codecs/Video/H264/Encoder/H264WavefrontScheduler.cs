// The threaded shell around WavefrontAllocator (Phase 8 Stage 3 design, revision 3, §4.1, §5.11–§5.13, §11.5–§11.6): a
// fixed set of helper threads shared by every registered encoder slot. One lock (_gate) serialises allocator
// transitions; everything else happens outside it. Owners never take the lock per picture: they write a per-slot
// mailbox word lock-free, mark the slot dirty and, if a helper is parked, wake one. Every critical section begins by
// absorbing all dirty mail, then makes exactly one allocator call, collects the helpers it asks to wake and leaves; job
// attachment, unit execution, detachment, wake signals and diagnostics all happen after leaving. A helper that is
// attached and has no reason to decide keeps working without the lock (the fast path). Nothing in production
// constructs the scheduler yet.
//
// Safety does not depend on timing. Grants name (slot, version, generation); a helper resolves the slot's job only for
// a live version inside the transition that issued the grant, and the job's TryAttach refuses any other incarnation or
// generation. Every helper-originated call carries the operation token of the instruction it follows; a rejected call
// cannot happen in a correct scheduler, so it is treated as a scheduler fault. A fault outside a job retires the helper
// after it detaches; a failure inside a job is recorded in the job and the helper keeps serving. Shutdown wakes every
// helper; healthy helpers leave at their next boundary or commit. A permanently stalled helper is never terminated:
// Dispose waits for one total deadline and then leaves its state intact.

using System.Diagnostics;
using System.Numerics;

namespace RTSP.IngestService.Media.Codecs.Video.H264.Encoder;

/// <summary>A picture that pool helpers can join, as the scheduler sees it.</summary>
internal interface IH264WavefrontSchedulerJob
{
    /// <summary>Gets whether a unit (band, code row or open deblock row) remains claimable.</summary>
    /// <remarks>Read inside the scheduler lock: it must be a non-blocking, non-allocating read that never throws.</remarks>
    bool HasClaimableWork { get; }

    /// <summary>Gets whether the open picture has every code row claimed and its deblocking not yet opened (deblock rows an attached helper can expect).</summary>
    /// <remarks>Read by an attached helper outside the lock and never an allocator input: it must be a non-blocking, non-allocating read that never throws, false once the picture is abandoned, cancelled or closed.</remarks>
    bool IsDeblockingPending { get; }

    /// <summary>Attaches a helper if the picture is open, belongs to the slot incarnation and generation, and fewer than <paramref name="cap"/> helpers are attached.</summary>
    /// <param name="version">The slot incarnation version named by the grant.</param>
    /// <param name="generation">The picture generation named by the grant.</param>
    /// <param name="cap">The most helpers the slot may hold.</param>
    /// <param name="worker">The worker index taken, when attached.</param>
    /// <returns>Whether the helper attached.</returns>
    bool TryAttach(int version, long generation, int cap, out int worker);

    /// <summary>Claims and executes one unit as an attached worker.</summary>
    /// <param name="worker">The worker index.</param>
    /// <returns>The macroblocks to charge (the row width for a completed code row, otherwise 0), or -1 if no unit was claimable.</returns>
    int RunUnit(int worker);

    /// <summary>Records a failure raised by <see cref="RunUnit"/>; the first failure wins and abandons the picture.</summary>
    /// <param name="error">The failure.</param>
    void Fail(Exception error);

    /// <summary>Detaches an attached worker; the helper never touches the job again until a new attachment.</summary>
    /// <param name="worker">The worker index.</param>
    void Detach(int worker);
}

/// <summary>A scheduler critical section.</summary>
internal enum H264WavefrontSection : byte
{
    /// <summary>A parked helper woke.</summary>
    Wake,

    /// <summary>A helper's attach was refused.</summary>
    AttachFailed,

    /// <summary>A helper reached a unit boundary.</summary>
    Reevaluate,

    /// <summary>A migrating helper detached and commits its move.</summary>
    Commit,

    /// <summary>A helper detached without migrating.</summary>
    Detached,

    /// <summary>A faulted helper retires.</summary>
    Retire,

    /// <summary>An owner registers.</summary>
    RegisterOwner,

    /// <summary>An owner deregisters.</summary>
    DeregisterOwner,

    /// <summary>A slot registers.</summary>
    RegisterSlot,

    /// <summary>A slot deregisters.</summary>
    DeregisterSlot,

    /// <summary>The scheduler stops.</summary>
    Shutdown,
}

/// <summary>How a helper spent time outside the scheduler lock.</summary>
internal enum H264WavefrontHelperActivity : byte
{
    /// <summary>Executing a unit.</summary>
    Unit,

    /// <summary>Attaching to a picture.</summary>
    Attach,

    /// <summary>Detaching from a picture.</summary>
    Detach,

    /// <summary>Parked.</summary>
    Parked,

    /// <summary>Lingered attached, holding no unit, until deblocking opened with a row to claim.</summary>
    LingerOpened,

    /// <summary>Lingered until an urgent allocator state needed a decision.</summary>
    LingerUrgent,

    /// <summary>Lingered until unabsorbed mail needed a decision.</summary>
    LingerMail,

    /// <summary>Lingered until the picture was abandoned, cancelled or closed, or deblocking opened with no row left to claim.</summary>
    LingerEnded,
}

/// <summary>A test and measurement observer of the scheduler; null in production. Every method is called outside the scheduler lock.</summary>
internal interface IH264WavefrontSchedulerProbe
{
    /// <summary>A critical section ended.</summary>
    /// <param name="helper">The helper, or -1 for an owner or <see cref="H264WavefrontScheduler.Shutdown"/>.</param>
    /// <param name="section">The section.</param>
    /// <param name="result">The instruction kind for a helper section; otherwise <see cref="WavefrontInstructionKind.Rejected"/>.</param>
    /// <param name="requested">The Stopwatch timestamp before acquiring the lock.</param>
    /// <param name="acquired">The timestamp once the lock was held.</param>
    /// <param name="released">The timestamp just before the lock was released.</param>
    /// <param name="contended">Whether the first, non-blocking acquisition attempt failed.</param>
    void OnSection(int helper, H264WavefrontSection section, WavefrontInstructionKind result, long requested, long acquired, long released, bool contended);

    /// <summary>A helper section absorbed a mailbox word.</summary>
    /// <param name="helper">The helper.</param>
    /// <param name="latency">Stopwatch ticks from the owner's write to the absorption.</param>
    void OnMailAbsorbed(int helper, long latency);

    /// <summary>A helper spent time outside the lock.</summary>
    /// <param name="helper">The helper.</param>
    /// <param name="activity">The activity.</param>
    /// <param name="ticks">The Stopwatch ticks.</param>
    void OnHelperActivity(int helper, H264WavefrontHelperActivity activity, long ticks);

    /// <summary>A helper caught an exception.</summary>
    /// <param name="helper">The helper.</param>
    /// <param name="error">The exception.</param>
    /// <param name="retired">True for a scheduler fault (the helper retired); false for a failure inside a job (recorded in the job).</param>
    void OnFault(int helper, Exception error, bool retired);
}

/// <summary>The process-wide pool of wavefront helper threads shared by every registered encoder slot.</summary>
internal sealed class H264WavefrontScheduler : IDisposable
{
    /// <summary>The total time <see cref="Dispose"/> waits for every helper thread, unless overridden.</summary>
    public static readonly TimeSpan DefaultJoinTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The largest generation a mailbox word can carry.</summary>
    public const long MaxGeneration = uint.MaxValue;

    /// <summary>The longest a parked helper waits before it rechecks.</summary>
    private static readonly TimeSpan ParkTimeout = TimeSpan.FromMilliseconds(100);

    /// <summary>Serialises allocator transitions and the scheduler state written with them.</summary>
    private readonly Lock _gate = new();

    /// <summary>The allocation authority; touched only under <see cref="_gate"/>.</summary>
    private readonly WavefrontAllocator _allocator;

    /// <summary>The job of each slot's live incarnation; under <see cref="_gate"/>.</summary>
    private readonly IH264WavefrontSchedulerJob?[] _jobs;

    /// <summary>The live version of each registered slot, or 0; under <see cref="_gate"/>.</summary>
    private readonly int[] _versions;

    /// <summary>The cap of each registered slot; under <see cref="_gate"/>.</summary>
    private readonly int[] _caps;

    /// <summary>The claimable-work input last passed to the allocator per slot; under <see cref="_gate"/>.</summary>
    private readonly bool[] _work;

    /// <summary>Slots whose absorbed state is published; under <see cref="_gate"/>.</summary>
    private readonly ulong[] _published;

    /// <summary>Per-slot mailbox words, written by owners lock-free: version, generation and the published bit.</summary>
    private readonly long[] _mailboxes;

    /// <summary>Per-slot timestamps of the latest mailbox write; written only when a probe is attached.</summary>
    private readonly long[] _mailStamps;

    /// <summary>Bits of slots with unabsorbed mail: owners set them, every critical section exchanges them to zero.</summary>
    private readonly long[] _dirty;

    /// <summary>The mail of one absorption; under <see cref="_gate"/>.</summary>
    private readonly WavefrontSlotMail[] _mail;

    /// <summary>Per-helper buffers for publication latencies copied out of a section; allocated only with a probe.</summary>
    private readonly long[][]? _latencies;

    /// <summary>Per-helper park events.</summary>
    private readonly ManualResetEventSlim[] _events;

    /// <summary>The helper threads.</summary>
    private readonly Thread[] _threads;

    /// <summary>The probe, or null.</summary>
    private readonly IH264WavefrontSchedulerProbe? _probe;

    /// <summary>A test-only action run inside the lock between absorption and the allocator call of a helper section; null otherwise.</summary>
    private readonly Action<int>? _afterAbsorb;

    /// <summary>The total join deadline of <see cref="Dispose"/>.</summary>
    private readonly TimeSpan _joinTimeout;

    /// <summary>Nonzero when some slot may have unabsorbed mail; set by owners after the dirty bit, cleared before the exchange.</summary>
    private int _mailPending;

    /// <summary>The allocator's urgent flag, published after every section for the helpers' fast path.</summary>
    private int _urgent;

    /// <summary>Bits of helpers that are parked or about to park.</summary>
    private long _parkedMask;

    /// <summary>Set by <see cref="Shutdown"/>.</summary>
    private volatile bool _stopping;

    /// <summary>Set by a <see cref="Dispose"/> that joined every helper.</summary>
    private volatile bool _joined;

    /// <summary>1 once the park events were disposed.</summary>
    private int _eventsDisposed;

    /// <summary>Deregistering owners still signalling park events; they no longer count as owners, so disposal waits for them.</summary>
    private int _signalling;

    /// <summary>Scheduler faults: exceptions outside a job and rejected calls; each retired a helper.</summary>
    private int _schedulerFaults;

    /// <summary>Failures inside a job, recorded in the job.</summary>
    private int _jobFaults;

    /// <summary>Detaches that threw while retiring a faulted helper.</summary>
    private int _detachFaults;

    /// <summary>Pending macroblocks discarded at retirement.</summary>
    private long _discardedPending;

    /// <summary>The latest scheduler fault, or null.</summary>
    private Exception? _lastFault;

    /// <summary>Macroblocks charged to incarnations that have since deregistered (diagnostic); under <see cref="_gate"/>.</summary>
    private long _endedCharged;

    /// <summary>Initializes a new instance of the <see cref="H264WavefrontScheduler"/> class and starts its helper threads.</summary>
    /// <param name="slotCount">The slot registry size.</param>
    /// <param name="helperCount">The helper threads, 1 to <see cref="WavefrontAllocator.MaxHelpers"/>.</param>
    /// <param name="processorCount">The logical processor count the budget is computed from.</param>
    /// <param name="reservedProcessors">Processors left to the rest of the service.</param>
    /// <param name="quantum">The units a helper completes before it may rotate to a waiting slot.</param>
    /// <param name="probe">A test and measurement observer, or null.</param>
    /// <param name="joinTimeout">The total join deadline of <see cref="Dispose"/>; null selects <see cref="DefaultJoinTimeout"/>.</param>
    /// <param name="afterAbsorb">Test only: runs inside the lock between absorption and the allocator call of each helper section.</param>
    public H264WavefrontScheduler(
        int slotCount,
        int helperCount,
        int processorCount,
        int reservedProcessors,
        int quantum,
        IH264WavefrontSchedulerProbe? probe = null,
        TimeSpan? joinTimeout = null,
        Action<int>? afterAbsorb = null)
    {
        _allocator = new WavefrontAllocator(slotCount, helperCount, processorCount, reservedProcessors, quantum);
        _jobs = new IH264WavefrontSchedulerJob?[slotCount];
        _versions = new int[slotCount];
        _caps = new int[slotCount];
        _work = new bool[slotCount];
        _published = new ulong[(slotCount + 63) >> 6];
        _mailboxes = new long[slotCount];
        _mailStamps = new long[slotCount];
        _dirty = new long[(slotCount + 63) >> 6];
        _mail = new WavefrontSlotMail[slotCount];
        _probe = probe;
        _afterAbsorb = afterAbsorb;
        _joinTimeout = joinTimeout ?? DefaultJoinTimeout;
        if (probe is not null)
        {
            _latencies = new long[helperCount][];
            for (var h = 0; h < helperCount; h++)
            {
                _latencies[h] = new long[slotCount];
            }
        }

        Quantum = quantum;
        _events = new ManualResetEventSlim[helperCount];
        _threads = new Thread[helperCount];
        for (var h = 0; h < helperCount; h++)
        {
            _events[h] = new ManualResetEventSlim(false);
            _threads[h] = new Thread(Run) { IsBackground = true, Name = $"H.264 wavefront scheduler helper {h + 1}" };
        }

        for (var h = 0; h < helperCount; h++)
        {
            _threads[h].Start(h);
        }
    }

    /// <summary>Gets the quantum Q.</summary>
    public int Quantum { get; }

    /// <summary>Gets the helper count.</summary>
    public int HelperCount => _threads.Length;

    /// <summary>Gets the slot registry size.</summary>
    public int SlotCount => _mailboxes.Length;

    /// <summary>Gets whether <see cref="Shutdown"/> was called.</summary>
    public bool Stopping => _stopping;

    /// <summary>Gets the helper threads still running.</summary>
    public int LiveHelperThreads
    {
        get
        {
            var live = 0;
            foreach (var thread in _threads)
            {
                live += thread.IsAlive ? 1 : 0;
            }

            return live;
        }
    }

    /// <summary>Gets whether a <see cref="Dispose"/> joined every helper thread.</summary>
    public bool Joined => _joined;

    /// <summary>Gets whether the park events were disposed.</summary>
    public bool EventsDisposed => Volatile.Read(ref _eventsDisposed) != 0;

    /// <summary>Gets the scheduler faults (each retired a helper).</summary>
    public int SchedulerFaults => Volatile.Read(ref _schedulerFaults);

    /// <summary>Gets the failures inside jobs.</summary>
    public int JobFaults => Volatile.Read(ref _jobFaults);

    /// <summary>Gets the detaches that threw while retiring a faulted helper.</summary>
    public int DetachFaults => Volatile.Read(ref _detachFaults);

    /// <summary>Gets the pending macroblocks discarded at retirement.</summary>
    public long DiscardedPendingMacroblocks => Interlocked.Read(ref _discardedPending);

    /// <summary>Gets the latest scheduler fault, or null.</summary>
    public Exception? LastFault => Volatile.Read(ref _lastFault);

    /// <summary>Registers an owner (every encoder, eligible or not) for the concurrency budget.</summary>
    /// <returns>False if the scheduler is stopping.</returns>
    public bool RegisterOwner()
    {
        var requested = Acquire(out var contended, out var acquired);
        bool registered;
        ulong wakes;
        long released;
        try
        {
            wakes = AbsorbLocked(null, out _);
            registered = _allocator.RegisterOwner();
            released = LeaveLocked();
        }
        finally
        {
            _gate.Exit();
        }

        Finish(-1, H264WavefrontSection.RegisterOwner, WavefrontInstructionKind.Rejected, requested, acquired, released, contended, wakes, -1, null, 0);
        return registered;
    }

    /// <summary>Deregisters an owner.</summary>
    /// <returns>False if no owner is registered.</returns>
    public bool DeregisterOwner()
    {
        var requested = Acquire(out var contended, out var acquired);
        bool deregistered;
        bool raised;
        bool owners;
        ulong wakes;
        long released;
        try
        {
            wakes = AbsorbLocked(null, out _);
            var budget = _allocator.Budget;
            deregistered = _allocator.DeregisterOwner();
            raised = _allocator.Budget > budget && _allocator.Urgent;
            owners = _allocator.ActiveOwners != 0;
            if (wakes != 0 || raised)
            {
                Interlocked.Increment(ref _signalling);
            }

            released = LeaveLocked();
        }
        finally
        {
            _gate.Exit();
        }

        try
        {
            Finish(-1, H264WavefrontSection.DeregisterOwner, WavefrontInstructionKind.Rejected, requested, acquired, released, contended, wakes, -1, null, 0);

            // A larger budget grants nothing by itself; a parked helper's next decision uses it.
            if (raised && !_stopping)
            {
                WakeOneParked();
            }
        }
        finally
        {
            if (wakes != 0 || raised)
            {
                Interlocked.Decrement(ref _signalling);
            }
        }

        if (deregistered && !owners && _joined)
        {
            DisposeEvents();
        }

        return deregistered;
    }

    /// <summary>Registers an eligible encoder's slot.</summary>
    /// <param name="job">The encoder's job; its pictures are offered to helpers once published.</param>
    /// <param name="cap">The most helpers the slot may hold.</param>
    /// <returns>The registration; the owner publishes with its slot and version.</returns>
    public WavefrontSlotRegistration RegisterSlot(IH264WavefrontSchedulerJob job, int cap)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cap);
        var requested = Acquire(out var contended, out var acquired);
        WavefrontSlotRegistration registration;
        ulong wakes;
        long released;
        try
        {
            wakes = AbsorbLocked(null, out _);
            registration = _allocator.RegisterSlot(cap);
            if (registration.Outcome == WavefrontRegistrationOutcome.Registered)
            {
                var s = registration.Slot;
                _jobs[s] = job;
                _versions[s] = registration.Version;
                _caps[s] = cap;
                _work[s] = false;
                _published[s >> 6] &= ~(1UL << s);
            }

            released = LeaveLocked();
        }
        finally
        {
            _gate.Exit();
        }

        Finish(-1, H264WavefrontSection.RegisterSlot, WavefrontInstructionKind.Rejected, requested, acquired, released, contended, wakes, -1, null, 0);
        return registration;
    }

    /// <summary>Deregisters a slot between pictures: its job is closed with no helper attached.</summary>
    /// <param name="slot">The slot.</param>
    /// <param name="version">The version returned at registration.</param>
    /// <returns>False if that incarnation is not live.</returns>
    public bool DeregisterSlot(int slot, int version)
    {
        var requested = Acquire(out var contended, out var acquired);
        bool deregistered;
        ulong wakes;
        long released;
        try
        {
            wakes = AbsorbLocked(null, out _);
            var charged = (uint)slot < (uint)_versions.Length && _versions[slot] == version ? _allocator.GetSlot(slot).Charged : 0;
            deregistered = _allocator.DeregisterSlot(slot, version);
            if (deregistered)
            {
                _endedCharged += charged;
                _jobs[slot] = null;
                _versions[slot] = 0;
                _caps[slot] = 0;
                _work[slot] = false;
                _published[slot >> 6] &= ~(1UL << slot);
            }

            released = LeaveLocked();
        }
        finally
        {
            _gate.Exit();
        }

        Finish(-1, H264WavefrontSection.DeregisterSlot, WavefrontInstructionKind.Rejected, requested, acquired, released, contended, wakes, -1, null, 0);
        return deregistered;
    }

    /// <summary>Publishes an opened picture of a registered slot, lock-free; a parked helper is woken.</summary>
    /// <param name="slot">The slot.</param>
    /// <param name="version">The version returned at registration.</param>
    /// <param name="generation">The picture generation, 1 to <see cref="MaxGeneration"/>, increasing per picture.</param>
    public void Publish(int slot, int version, long generation)
    {
        if (Post(slot, version, generation, published: true) && !_stopping)
        {
            WakeOneParked();
        }
    }

    /// <summary>Withdraws a closed picture of a registered slot, lock-free.</summary>
    /// <param name="slot">The slot.</param>
    /// <param name="version">The version returned at registration.</param>
    /// <param name="generation">The picture generation.</param>
    public void Unpublish(int slot, int version, long generation) => Post(slot, version, generation, published: false);

    /// <summary>Stops the scheduler: no further grants or commits; every helper is woken and leaves at its next boundary or commit.</summary>
    public void Shutdown()
    {
        var requested = Acquire(out var contended, out var acquired);
        ulong wakes;
        long released;
        try
        {
            _allocator.Shutdown();
            wakes = WakesLocked();
            _stopping = true;
            released = LeaveLocked();
        }
        finally
        {
            _gate.Exit();
        }

        Finish(-1, H264WavefrontSection.Shutdown, WavefrontInstructionKind.Rejected, requested, acquired, released, contended, wakes, -1, null, 0);
    }

    /// <summary>Shuts down and waits up to one total deadline for every helper thread; park events are disposed only once every helper joined and no owner is registered.</summary>
    public void Dispose()
    {
        Shutdown();
        var deadline = Stopwatch.GetTimestamp() + (long)(_joinTimeout.TotalSeconds * Stopwatch.Frequency);
        var joined = true;
        foreach (var thread in _threads)
        {
            var remaining = Math.Max(0, deadline - Stopwatch.GetTimestamp());
            joined &= thread.Join(TimeSpan.FromSeconds((double)remaining / Stopwatch.Frequency));
        }

        if (!joined)
        {
            return;
        }

        _joined = true;
        bool owners;
        lock (_gate)
        {
            owners = _allocator.ActiveOwners != 0;
        }

        if (!owners)
        {
            DisposeEvents();
        }
    }

    /// <summary>Test only: runs a read of the allocator under the lock.</summary>
    /// <typeparam name="T">The result type.</typeparam>
    /// <param name="read">The read; it must not call back into the scheduler.</param>
    /// <returns>The result.</returns>
    internal T Inspect<T>(Func<WavefrontAllocator, T> read)
    {
        lock (_gate)
        {
            return read(_allocator);
        }
    }

    /// <summary>Test only: returns the macroblocks charged to incarnations that have since deregistered.</summary>
    /// <returns>The macroblocks.</returns>
    internal long EndedCharged()
    {
        lock (_gate)
        {
            return _endedCharged;
        }
    }

    /// <summary>Encodes a mailbox word: version (31 bits), generation (32 bits), published (1 bit); 0 is no mail.</summary>
    private static long Encode(int version, long generation, bool published) =>
        (long)(((ulong)(uint)version << 33) | ((ulong)generation << 1) | (published ? 1UL : 0UL));

    /// <summary>Returns a mailbox word's version.</summary>
    private static int VersionOf(long word) => (int)((ulong)word >> 33);

    /// <summary>Writes a slot's mailbox word unless a later incarnation already owns it, then marks the slot dirty.</summary>
    /// <returns>Whether the word was written.</returns>
    private bool Post(int slot, int version, long generation, bool published)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(slot);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(slot, _mailboxes.Length);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(version);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(generation);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(generation, MaxGeneration);
        var word = Encode(version, generation, published);
        if (_probe is not null)
        {
            Volatile.Write(ref _mailStamps[slot], Stopwatch.GetTimestamp());
        }

        // A stale owner of an earlier incarnation must not overwrite the word of the incarnation that replaced it.
        ref var box = ref _mailboxes[slot];
        var current = Volatile.Read(ref box);
        while (true)
        {
            if (current != 0 && VersionOf(current) > version)
            {
                return false;
            }

            var seen = Interlocked.CompareExchange(ref box, word, current);
            if (seen == current)
            {
                break;
            }

            current = seen;
        }

        // The word, then the dirty bit, then the summary: a section clears the summary before exchanging the bits, so a
        // section that misses the summary still finds the bit, and one that finds neither started before the word.
        Interlocked.Or(ref _dirty[slot >> 6], 1L << (slot & 63));
        Interlocked.Exchange(ref _mailPending, 1);
        return true;
    }

    /// <summary>Wakes the lowest parked helper, if any.</summary>
    private void WakeOneParked()
    {
        var parked = Volatile.Read(ref _parkedMask);
        if (parked != 0)
        {
            _events[BitOperations.TrailingZeroCount(parked)].Set();
        }
    }

    /// <summary>Acquires the lock, recording contention and timestamps when a probe is attached.</summary>
    private long Acquire(out bool contended, out long acquired)
    {
        var timed = _probe is not null;
        var requested = timed ? Stopwatch.GetTimestamp() : 0;
        contended = !_gate.TryEnter();
        if (contended)
        {
            _gate.Enter();
        }

        acquired = timed ? Stopwatch.GetTimestamp() : 0;
        return requested;
    }

    /// <summary>Publishes the urgent flag for the fast path and returns the release timestamp; still under the lock.</summary>
    private long LeaveLocked()
    {
        Volatile.Write(ref _urgent, _allocator.Urgent ? 1 : 0);
        return _probe is not null ? Stopwatch.GetTimestamp() : 0;
    }

    /// <summary>After leaving the lock: wakes the helpers a section granted, then reports to the probe.</summary>
    private void Finish(int helper, H264WavefrontSection section, WavefrontInstructionKind result, long requested, long acquired, long released, bool contended, ulong wakes, int self, long[]? latencies, int latencyCount)
    {
        if (self >= 0)
        {
            wakes &= ~(1UL << self);
        }

        while (wakes != 0)
        {
            _events[BitOperations.TrailingZeroCount(wakes)].Set();
            wakes &= wakes - 1;
        }

        if (_probe is { } probe)
        {
            probe.OnSection(helper, section, result, requested, acquired, released, contended);
            for (var i = 0; i < latencyCount; i++)
            {
                probe.OnMailAbsorbed(helper, latencies![i]);
            }
        }
    }

    /// <summary>Returns the helpers the last allocator call asks to wake, as a bit mask.</summary>
    private ulong WakesLocked()
    {
        var mask = 0UL;
        foreach (var h in _allocator.Wakes)
        {
            mask |= 1UL << h;
        }

        return mask;
    }

    /// <summary>Absorbs every dirty mailbox word, after refreshing the claimable-work inputs; under the lock.</summary>
    /// <param name="latencies">A buffer for publication latencies, or null.</param>
    /// <param name="latencyCount">The latencies written.</param>
    /// <returns>The helpers granted by the absorption, as a bit mask.</returns>
    private ulong AbsorbLocked(long[]? latencies, out int latencyCount)
    {
        latencyCount = 0;
        var now = latencies is not null ? Stopwatch.GetTimestamp() : 0;
        Interlocked.Exchange(ref _mailPending, 0);
        var count = 0;
        for (var w = 0; w < _dirty.Length; w++)
        {
            var bits = (ulong)Interlocked.Exchange(ref _dirty[w], 0);
            while (bits != 0)
            {
                var s = (w << 6) + BitOperations.TrailingZeroCount(bits);
                bits &= bits - 1;
                var word = (ulong)Volatile.Read(ref _mailboxes[s]);
                if (word == 0)
                {
                    continue;
                }

                _mail[count++] = new WavefrontSlotMail(s, (int)(word >> 33), (long)((word >> 1) & uint.MaxValue), (word & 1) != 0);
                if (latencies is not null)
                {
                    latencies[latencyCount++] = now - Volatile.Read(ref _mailStamps[s]);
                }
            }
        }

        // Work inputs first, including the slots this mail publishes, so the absorption's grants see them.
        for (var i = 0; i < count; i++)
        {
            ref readonly var m = ref _mail[i];
            if (m.Published && m.Version == _versions[m.Slot])
            {
                RefreshWorkLocked(m.Slot);
            }
        }

        for (var w = 0; w < _published.Length; w++)
        {
            var bits = _published[w];
            while (bits != 0)
            {
                RefreshWorkLocked((w << 6) + BitOperations.TrailingZeroCount(bits));
                bits &= bits - 1;
            }
        }

        if (count == 0)
        {
            return 0;
        }

        _allocator.Absorb(_mail.AsSpan(0, count));
        var wakes = WakesLocked();
        for (var i = 0; i < count; i++)
        {
            var s = _mail[i].Slot;
            if (_allocator.GetSlot(s).Published)
            {
                _published[s >> 6] |= 1UL << s;
            }
            else
            {
                _published[s >> 6] &= ~(1UL << s);
            }
        }

        return wakes;
    }

    /// <summary>Passes a slot's claimable-work state to the allocator if it changed; under the lock.</summary>
    private void RefreshWorkLocked(int slot)
    {
        if (_jobs[slot] is not { } job)
        {
            return;
        }

        var work = job.HasClaimableWork;
        if (work != _work[slot])
        {
            _work[slot] = work;
            _allocator.SetWork(slot, _versions[slot], work);
        }
    }

    /// <summary>A helper critical section: absorption, then one allocator call; the attach target is resolved for a live grant.</summary>
    private WavefrontInstruction HelperSection(int helper, H264WavefrontSection section, long op, long delta, int units, bool jobHasWork, out IH264WavefrontSchedulerJob? job, out int cap)
    {
        if (section is H264WavefrontSection.Wake or H264WavefrontSection.AttachFailed or H264WavefrontSection.Commit or H264WavefrontSection.Detached)
        {
            // Any of these may park the helper; a grant's wake that follows this section must find the event unset.
            _events[helper].Reset();
        }

        var latencies = _latencies?[helper];
        var requested = Acquire(out var contended, out var acquired);
        WavefrontInstruction instruction;
        ulong wakes;
        int latencyCount;
        long released;
        try
        {
            wakes = AbsorbLocked(latencies, out latencyCount);
            _afterAbsorb?.Invoke(helper);
            instruction = section switch
            {
                H264WavefrontSection.Wake => _allocator.OnWake(helper),
                H264WavefrontSection.AttachFailed => _allocator.OnAttachFailed(helper, op),
                H264WavefrontSection.Reevaluate => _allocator.Reevaluate(helper, op, delta, units, jobHasWork),
                H264WavefrontSection.Commit => _allocator.CommitMove(helper, op),
                H264WavefrontSection.Detached => _allocator.OnDetached(helper, op, delta),
                _ => throw new ArgumentOutOfRangeException(nameof(section)),
            };

            wakes |= WakesLocked();
            if (instruction.Kind == WavefrontInstructionKind.Attach && _versions[instruction.Slot] == instruction.Version && instruction.Version != 0)
            {
                job = _jobs[instruction.Slot];
                cap = _caps[instruction.Slot];
            }
            else
            {
                job = null;
                cap = 0;
            }

            released = LeaveLocked();
        }
        finally
        {
            _gate.Exit();
        }

        Finish(helper, section, instruction.Kind, requested, acquired, released, contended, wakes, helper, latencies, latencyCount);
        return instruction;
    }

    /// <summary>Retires a faulted helper; it has already detached if it was attached.</summary>
    private void RetireSection(int helper)
    {
        var requested = Acquire(out var contended, out var acquired);
        ulong wakes;
        long released;
        try
        {
            wakes = AbsorbLocked(null, out _);
            _ = _allocator.Retire(helper);
            wakes |= WakesLocked();
            released = LeaveLocked();
        }
        finally
        {
            _gate.Exit();
        }

        Finish(helper, H264WavefrontSection.Retire, WavefrontInstructionKind.Rejected, requested, acquired, released, contended, wakes, helper, null, 0);
    }

    /// <summary>Disposes the park events once.</summary>
    private void DisposeEvents()
    {
        if (Interlocked.Exchange(ref _eventsDisposed, 1) != 0)
        {
            return;
        }

        var spin = default(SpinWait);
        while (Volatile.Read(ref _signalling) != 0)
        {
            spin.SpinOnce();
        }

        foreach (var e in _events)
        {
            e.Dispose();
        }
    }

    /// <summary>Returns whether a helper on the fast path must take the lock: an urgent allocator state or unabsorbed mail.</summary>
    private bool MustDecide() => (Volatile.Read(ref _urgent) | Volatile.Read(ref _mailPending)) != 0;

    /// <summary>A helper thread.</summary>
    /// <param name="state">The helper index.</param>
    private void Run(object? state)
    {
        var helper = (int)state!;
        IH264WavefrontSchedulerJob? job = null;
        var attached = false;
        var worker = 0;
        long pending = 0;
        try
        {
            var instruction = HelperSection(helper, H264WavefrontSection.Wake, 0, 0, 0, false, out var next, out var cap);
            while (true)
            {
                switch (instruction.Kind)
                {
                    case WavefrontInstructionKind.Park:
                        instruction = ParkAndWake(helper, out next, out cap);
                        break;
                    case WavefrontInstructionKind.Exit:
                        return;
                    case WavefrontInstructionKind.Attach:
                        job = next;
                        instruction = Attach(helper, job, instruction, cap, ref attached, ref worker, ref pending, out next, out cap);
                        break;
                    default:
                        throw new InvalidOperationException($"The allocator returned {instruction.Kind} to helper {helper}.");
                }
            }
        }
        catch (Exception error)
        {
            Fault(helper, job, attached, worker, pending, error);
        }
        finally
        {
            Interlocked.And(ref _parkedMask, ~(1L << helper));
        }
    }

    /// <summary>Parks until woken or the park timeout, then asks the allocator.</summary>
    private WavefrontInstruction ParkAndWake(int helper, out IH264WavefrontSchedulerJob? next, out int cap)
    {
        var bit = 1L << helper;
        var parked = _probe is not null ? Stopwatch.GetTimestamp() : 0;

        // Set the bit before reading the summary; an owner writes the summary before reading the bits. With both
        // interlocked, either the owner sees this helper and wakes it, or this helper sees the mail and does not wait.
        Interlocked.Or(ref _parkedMask, bit);
        if (Volatile.Read(ref _mailPending) == 0 && !_stopping)
        {
            _ = _events[helper].Wait(ParkTimeout);
        }

        Interlocked.And(ref _parkedMask, ~bit);
        _probe?.OnHelperActivity(helper, H264WavefrontHelperActivity.Parked, Stopwatch.GetTimestamp() - parked);
        return HelperSection(helper, H264WavefrontSection.Wake, 0, 0, 0, false, out next, out cap);
    }

    /// <summary>Carries out an attach instruction: attaches and works, or reports the refusal.</summary>
    private WavefrontInstruction Attach(int helper, IH264WavefrontSchedulerJob? job, WavefrontInstruction instruction, int cap, ref bool attached, ref int worker, ref long pending, out IH264WavefrontSchedulerJob? next, out int nextCap)
    {
        var started = _probe is not null ? Stopwatch.GetTimestamp() : 0;

        // A grant whose incarnation ended before it was delivered resolves to no job: refused before any job is touched.
        attached = job is not null && job.TryAttach(instruction.Version, instruction.Generation, cap, out worker);
        _probe?.OnHelperActivity(helper, H264WavefrontHelperActivity.Attach, Stopwatch.GetTimestamp() - started);
        if (!attached)
        {
            worker = 0;
            return Decided(HelperSection(helper, H264WavefrontSection.AttachFailed, instruction.Op, 0, 0, false, out next, out nextCap));
        }

        return Work(helper, job!, instruction.Op, ref attached, worker, ref pending, out next, out nextCap);
    }

    /// <summary>Works on an attached picture until the allocator moves the helper away; returns the instruction after leaving it.</summary>
    private WavefrontInstruction Work(int helper, IH264WavefrontSchedulerJob job, long op, ref bool attached, int worker, ref long pending, out IH264WavefrontSchedulerJob? next, out int cap)
    {
        var probe = _probe;
        var units = 0;

        // The first claim waits for an urgent decision (for example, shutdown after a grant made while parked).
        var decide = MustDecide();
        var hasWork = !decide || job.HasClaimableWork;
        while (true)
        {
            if (!decide)
            {
                int macroblocks;
                var started = probe is not null ? Stopwatch.GetTimestamp() : 0;
                try
                {
                    macroblocks = job.RunUnit(worker);
                }
                catch (Exception error)
                {
                    // A failure inside the picture: recorded there; the helper leaves, reports and keeps serving.
                    Interlocked.Increment(ref _jobFaults);
                    job.Fail(error);
                    Detach(helper, job, worker, ref attached);
                    probe?.OnFault(helper, error, false);
                    var reported = Decided(HelperSection(helper, H264WavefrontSection.Detached, op, pending, 0, false, out next, out cap));
                    pending = 0;
                    return reported;
                }

                if (macroblocks >= 0)
                {
                    units++;
                    pending += macroblocks;
                }

                probe?.OnHelperActivity(helper, H264WavefrontHelperActivity.Unit, Stopwatch.GetTimestamp() - started);
                hasWork = macroblocks >= 0 && job.HasClaimableWork;
                if (!hasWork && !MustDecide() && job.IsDeblockingPending)
                {
                    hasWork = Linger(helper, job);
                }

                if (hasWork && units < Quantum && !MustDecide())
                {
                    continue;
                }
            }

            decide = false;
            var decision = Decided(HelperSection(helper, H264WavefrontSection.Reevaluate, op, pending, units, hasWork, out _, out _));
            pending = 0;
            op = decision.Op;
            switch (decision.Kind)
            {
                case WavefrontInstructionKind.Stay:
                    if (decision.ResetUnits)
                    {
                        units = 0;
                    }

                    continue;
                case WavefrontInstructionKind.DetachThenReport:
                    Detach(helper, job, worker, ref attached);
                    return Decided(HelperSection(helper, H264WavefrontSection.Detached, op, 0, 0, false, out next, out cap));
                case WavefrontInstructionKind.DetachThenCommit:
                    Detach(helper, job, worker, ref attached);
                    return Decided(HelperSection(helper, H264WavefrontSection.Commit, op, 0, 0, false, out next, out cap));
                default:
                    throw new InvalidOperationException($"The allocator returned {decision.Kind} at a unit boundary of helper {helper}.");
            }
        }
    }

    /// <summary>
    /// Stays attached, holding no unit, while the picture's deblocking is pending and no decision is needed (design
    /// revision 4, §21): the owner opens deblocking without a scheduler signal, so leaving here would cost a park and a
    /// wake. Ends on the first of deblocking opening, urgency, mail, abandonment, cancellation or Close.
    /// </summary>
    /// <returns>Whether a unit is claimable afterwards.</returns>
    private bool Linger(int helper, IH264WavefrontSchedulerJob job)
    {
        var started = _probe is not null ? Stopwatch.GetTimestamp() : 0;
        var spin = default(SpinWait);
        H264WavefrontHelperActivity exit;
        while (true)
        {
            if (!job.IsDeblockingPending)
            {
                exit = H264WavefrontHelperActivity.LingerOpened;
                break;
            }

            if (Volatile.Read(ref _urgent) != 0)
            {
                exit = H264WavefrontHelperActivity.LingerUrgent;
                break;
            }

            if (Volatile.Read(ref _mailPending) != 0)
            {
                exit = H264WavefrontHelperActivity.LingerMail;
                break;
            }

            spin.SpinOnce(-1);
        }

        var claimable = job.HasClaimableWork;
        if (_probe is { } probe)
        {
            probe.OnHelperActivity(helper, exit == H264WavefrontHelperActivity.LingerOpened && !claimable ? H264WavefrontHelperActivity.LingerEnded : exit, Stopwatch.GetTimestamp() - started);
        }

        return claimable;
    }

    /// <summary>Detaches from a job; the helper does not touch it again.</summary>
    private void Detach(int helper, IH264WavefrontSchedulerJob job, int worker, ref bool attached)
    {
        var started = _probe is not null ? Stopwatch.GetTimestamp() : 0;
        job.Detach(worker);
        attached = false;
        _probe?.OnHelperActivity(helper, H264WavefrontHelperActivity.Detach, Stopwatch.GetTimestamp() - started);
    }

    /// <summary>Returns an accepted instruction; a rejected call is a scheduler fault.</summary>
    private static WavefrontInstruction Decided(WavefrontInstruction instruction) =>
        instruction.Kind != WavefrontInstructionKind.Rejected ? instruction : throw new InvalidOperationException("The allocator rejected a helper call.");

    /// <summary>Handles a scheduler fault: detaches if attached, discards the pending service and retires the helper.</summary>
    private void Fault(int helper, IH264WavefrontSchedulerJob? job, bool attached, int worker, long pending, Exception error)
    {
        Interlocked.Increment(ref _schedulerFaults);
        Volatile.Write(ref _lastFault, error);
        if (attached && job is not null)
        {
            try
            {
                job.Detach(worker);
            }
            catch (Exception)
            {
                // The job stays attached; its owner's Close cannot complete (design §11.3). Counted, not hidden.
                Interlocked.Increment(ref _detachFaults);
            }
        }

        Interlocked.Add(ref _discardedPending, pending);
        RetireSection(helper);
        _probe?.OnFault(helper, error, true);
    }
}
