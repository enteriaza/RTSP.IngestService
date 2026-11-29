// Test infrastructure for the threaded wavefront scheduler (Stage 3b): a fake job that plays an encoder picture (rows
// claimed with interlocked increments, optional busy-spin per row, and optionally a deblocking phase the owner opens
// after the code rows, as Stage 3d.1's linger needs) and detects every protocol violation a helper could
// commit against it; a test owner that drives one slot's register/publish/complete/deregister cycle; a scriptable
// probe that can hold a helper at a precise point outside the scheduler lock; and the allocator invariant check run
// under the lock while helpers are live. Nothing here waits on time for correctness: holds use events, and timeouts
// only turn a hang into a failure.

using System.Collections.Concurrent;
using System.Diagnostics;
using RTSP.IngestService.Media.Codecs.Video.H264.Encoder;

namespace RTSP.IngestService.Tests.Media.Codecs.H264;

/// <summary>Violations and shared records of one scheduler test.</summary>
internal sealed class SchedulerLedger
{
    /// <summary>How long a test waits for anything before failing.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    /// <summary>The violations recorded.</summary>
    private int _violations;

    /// <summary>The first violation.</summary>
    private string? _first;

    /// <summary>Gets the jobs of live registrations, by (slot, version), for the invariant check.</summary>
    public ConcurrentDictionary<(int Slot, int Version), FakeSchedulerJob> Jobs { get; } = new();

    /// <summary>Gets the violations recorded.</summary>
    public int Violations => Volatile.Read(ref _violations);

    /// <summary>Gets the first violation, or null.</summary>
    public string? First => Volatile.Read(ref _first);

    /// <summary>Gets or sets whether helper-thread allocations between units are being measured (1) or not (0).</summary>
    public int Measuring;

    /// <summary>Bytes helper threads allocated between consecutive units while measuring.</summary>
    public long HelperAllocated;

    /// <summary>Helper inter-unit intervals measured.</summary>
    public long HelperIntervals;

    /// <summary>Records a violation.</summary>
    /// <param name="message">The violation.</param>
    public void Violation(string message)
    {
        if (Interlocked.Increment(ref _violations) == 1)
        {
            Volatile.Write(ref _first, message);
        }
    }

    /// <summary>Spins (yielding) until a condition holds or <see cref="Patience"/> elapses.</summary>
    /// <param name="condition">The condition.</param>
    /// <returns>Whether it held.</returns>
    public static bool WaitUntil(Func<bool> condition)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(Patience.TotalSeconds * Stopwatch.Frequency);
        var spin = default(SpinWait);
        while (!condition())
        {
            if (Stopwatch.GetTimestamp() > deadline)
            {
                return false;
            }

            spin.SpinOnce(20);
        }

        return true;
    }

    /// <summary>Spins until a condition holds or <see cref="Patience"/> elapses, never sleeping (as the encoder's owner waits for helpers).</summary>
    /// <param name="condition">The condition.</param>
    /// <returns>Whether it held.</returns>
    public static bool SpinUntil(Func<bool> condition)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(Patience.TotalSeconds * Stopwatch.Frequency);
        var spin = default(SpinWait);
        while (!condition())
        {
            if (Stopwatch.GetTimestamp() > deadline)
            {
                return false;
            }

            spin.SpinOnce(-1);
        }

        return true;
    }

    /// <summary>Busy-spins for a number of Stopwatch ticks.</summary>
    /// <param name="ticks">The ticks.</param>
    public static void Spin(long ticks)
    {
        if (ticks <= 0)
        {
            return;
        }

        var end = Stopwatch.GetTimestamp() + ticks;
        while (Stopwatch.GetTimestamp() < end)
        {
            Thread.SpinWait(8);
        }
    }
}

/// <summary>A fake encoder picture: rows claimed by the owner and attached helpers, with violation detection.</summary>
internal sealed class FakeSchedulerJob : IH264WavefrontSchedulerJob
{
    /// <summary>The closed bit of the state word; the low bits count attached helpers.</summary>
    private const int ClosedBit = 1 << 30;

    /// <summary>The job the current helper thread is attached to.</summary>
    [ThreadStatic]
    private static FakeSchedulerJob? _threadJob;

    /// <summary>The worker index the current helper thread holds.</summary>
    [ThreadStatic]
    private static int _threadWorker;

    /// <summary>The current thread's allocated bytes at its previous unit, or 0.</summary>
    [ThreadStatic]
    private static long _threadAllocated;

    /// <summary>The ledger.</summary>
    private readonly SchedulerLedger _ledger;

    /// <summary>Closed bit plus attached count.</summary>
    private int _state = ClosedBit;

    /// <summary>Worker indices in use (bits 1–30).</summary>
    private int _mask;

    /// <summary>The bound slot version.</summary>
    private int _version;

    /// <summary>The open picture's generation.</summary>
    private long _generation;

    /// <summary>The picture's rows.</summary>
    private int _rows;

    /// <summary>The next unclaimed row.</summary>
    private int _next;

    /// <summary>Rows completed.</summary>
    private int _done;

    /// <summary>Nonzero once a failure abandoned the picture.</summary>
    private int _abort;

    /// <summary>The picture's deblock rows; 0 for a picture without a deblocking phase.</summary>
    private int _deblockRows;

    /// <summary>1 once the owner opened deblocking.</summary>
    private int _deblockOpen;

    /// <summary>The next unclaimed deblock row.</summary>
    private int _nextDeblock;

    /// <summary>Deblock rows completed.</summary>
    private int _deblocked;

    /// <summary>Deblock rows completed by helpers since construction.</summary>
    private long _helperDeblockRows;

    /// <summary>Reads of <see cref="IsDeblockingPending"/> that returned true.</summary>
    private long _pendingReads;

    /// <summary>Helper units started (fault injection counter).</summary>
    private int _helperUnits;

    /// <summary>Rows completed by helpers since construction.</summary>
    private long _helperRows;

    /// <summary>The largest attached count observed.</summary>
    private int _maxAttached;

    /// <summary>The first failure.</summary>
    private Exception? _failure;

    /// <summary>Initializes a new instance of the <see cref="FakeSchedulerJob"/> class.</summary>
    /// <param name="ledger">The ledger.</param>
    /// <param name="rowWidth">Macroblocks per row.</param>
    /// <param name="unitTicks">Busy-spin per row, in Stopwatch ticks.</param>
    public FakeSchedulerJob(SchedulerLedger ledger, int rowWidth = 4, long unitTicks = 0)
    {
        _ledger = ledger;
        RowWidth = rowWidth;
        UnitTicks = unitTicks;
    }

    /// <summary>Gets the macroblocks per row.</summary>
    public int RowWidth { get; }

    /// <summary>Gets or sets the busy-spin per row, in Stopwatch ticks.</summary>
    public long UnitTicks { get; set; }

    /// <summary>Gets or sets the slot version this job belongs to (bound after registration, before publication).</summary>
    public int Version
    {
        get => Volatile.Read(ref _version);
        set => Volatile.Write(ref _version, value);
    }

    /// <summary>Gets or sets the helper unit count at which <see cref="RunUnit"/> throws (0: never).</summary>
    public int ThrowAtHelperUnit { get; set; }

    /// <summary>The number of further <see cref="TryAttach"/> calls that throw (a scheduler fault).</summary>
    public int AttachFaults;

    /// <summary>Gets or sets an event a helper's <see cref="RunUnit"/> waits for before claiming (a stall), or null.</summary>
    public ManualResetEventSlim? UnitGate { get; set; }

    /// <summary>Gets an event set whenever a helper attaches.</summary>
    public ManualResetEventSlim AttachedSignal { get; } = new(false);

    /// <summary>Gets an event set when a helper enters a stalled <see cref="RunUnit"/>.</summary>
    public ManualResetEventSlim StallReached { get; } = new(false);

    /// <summary>Gets the attached helper count.</summary>
    public int Attached => Volatile.Read(ref _state) & ~ClosedBit;

    /// <summary>Gets the open (or last) picture's generation.</summary>
    public long Generation => Volatile.Read(ref _generation);

    /// <summary>Gets the largest attached count observed.</summary>
    public int MaxAttached => Volatile.Read(ref _maxAttached);

    /// <summary>Gets the rows completed by helpers since construction.</summary>
    public long HelperRows => Interlocked.Read(ref _helperRows);

    /// <summary>Gets the macroblocks completed by helpers since construction.</summary>
    public long HelperMacroblocks => HelperRows * RowWidth;

    /// <summary>Gets the deblock rows completed by helpers since construction.</summary>
    public long HelperDeblockRows => Interlocked.Read(ref _helperDeblockRows);

    /// <summary>Gets the reads of <see cref="IsDeblockingPending"/> that returned true since construction.</summary>
    public long PendingReads => Interlocked.Read(ref _pendingReads);

    /// <summary>Gets the successful attachments.</summary>
    public int Attaches;

    /// <summary>Gets the attachment generations, in order (correctness tests only).</summary>
    public ConcurrentQueue<long> AttachGenerations { get; } = new();

    /// <summary>Gets the detachments.</summary>
    public int Detaches;

    /// <summary>Refusals because the picture was closed.</summary>
    public int RefusedClosed;

    /// <summary>Refusals because of a different generation.</summary>
    public int RefusedGeneration;

    /// <summary>Refusals because of a different slot incarnation.</summary>
    public int RefusedVersion;

    /// <summary>Refusals because the cap was reached.</summary>
    public int RefusedCap;

    /// <summary>Failures recorded by <see cref="Fail"/>.</summary>
    public int Failures;

    /// <summary>Gets the first failure, or null.</summary>
    public Exception? Failure => Volatile.Read(ref _failure);

    /// <summary>Gets or sets the cancellation token of every picture (set between pictures).</summary>
    public CancellationToken Token { get; set; }

    /// <summary>Gets or sets an event a pending <see cref="IsDeblockingPending"/> read waits for (holding a lingering helper at a known point), or null.</summary>
    public ManualResetEventSlim? PendingGate { get; set; }

    /// <summary>Gets an event set when a pending read is held by <see cref="PendingGate"/>.</summary>
    public ManualResetEventSlim PendingStalled { get; } = new(false);

    /// <summary>Gets or sets whether a helper's deblock unit throws (a job fault).</summary>
    public bool ThrowOnDeblock { get; set; }

    /// <summary>Gets whether a helper attachment counts toward allocation measurement in <see cref="RunUnit"/>.</summary>
    public bool MeasureAllocations { get; init; }

    /// <inheritdoc/>
    public bool HasClaimableWork => (Volatile.Read(ref _state) & ClosedBit) == 0 && Volatile.Read(ref _abort) == 0
        && (Volatile.Read(ref _next) < Volatile.Read(ref _rows) || (Volatile.Read(ref _deblockOpen) != 0 && Volatile.Read(ref _nextDeblock) < Volatile.Read(ref _deblockRows)));

    /// <inheritdoc/>
    public bool IsDeblockingPending
    {
        get
        {
            var pending = Volatile.Read(ref _deblockRows) > 0
                && (Volatile.Read(ref _state) & ClosedBit) == 0
                && Volatile.Read(ref _abort) == 0
                && !Token.IsCancellationRequested
                && Volatile.Read(ref _next) >= Volatile.Read(ref _rows)
                && Volatile.Read(ref _deblockOpen) == 0;
            if (pending)
            {
                Interlocked.Increment(ref _pendingReads);
                if (PendingGate is { IsSet: false } gate)
                {
                    PendingStalled.Set();
                    if (!gate.Wait(SchedulerLedger.Patience))
                    {
                        _ledger.Violation("A stalled pending read was never released.");
                    }
                }
            }

            return pending;
        }
    }

    /// <summary>Opens a picture (owner): the job must be closed with no helper attached.</summary>
    /// <param name="generation">The generation.</param>
    /// <param name="rows">The rows.</param>
    /// <param name="deblockRows">The deblock rows the owner opens after the code rows; 0 for none.</param>
    public void Begin(long generation, int rows, int deblockRows = 0)
    {
        if (Volatile.Read(ref _state) != ClosedBit)
        {
            _ledger.Violation($"Begin on an open or attached job (state {Volatile.Read(ref _state):X})");
        }

        Volatile.Write(ref _rows, rows);
        Volatile.Write(ref _next, 0);
        Volatile.Write(ref _done, 0);
        Volatile.Write(ref _abort, 0);
        Volatile.Write(ref _deblockRows, deblockRows);
        Volatile.Write(ref _deblockOpen, 0);
        Volatile.Write(ref _nextDeblock, 0);
        Volatile.Write(ref _deblocked, 0);
        Volatile.Write(ref _failure, null);
        Volatile.Write(ref _generation, generation);
        Volatile.Write(ref _state, 0);
    }

    /// <summary>Codes one row as the owner.</summary>
    /// <returns>Whether a row was claimed.</returns>
    public bool OwnerUnit()
    {
        if (Volatile.Read(ref _abort) != 0)
        {
            return false;
        }

        var row = Interlocked.Increment(ref _next) - 1;
        if (row >= Volatile.Read(ref _rows))
        {
            return false;
        }

        SchedulerLedger.Spin(UnitTicks);
        Interlocked.Increment(ref _done);
        return true;
    }

    /// <summary>Waits until every row is done or the picture was abandoned.</summary>
    /// <returns>False on timeout.</returns>
    public bool WaitDone() => SchedulerLedger.WaitUntil(() => Volatile.Read(ref _abort) != 0 || Volatile.Read(ref _done) >= Volatile.Read(ref _rows));

    /// <summary>Spins, never sleeping, until every row is done or the picture was abandoned.</summary>
    /// <returns>False on timeout.</returns>
    public bool SpinUntilDone() => SchedulerLedger.SpinUntil(() => Volatile.Read(ref _abort) != 0 || Volatile.Read(ref _done) >= Volatile.Read(ref _rows));

    /// <summary>Lets helpers claim deblock rows (owner), as the encoder does once every row is coded.</summary>
    public void OpenDeblocking() => Volatile.Write(ref _deblockOpen, 1);

    /// <summary>Deblocks one row as the owner.</summary>
    /// <returns>Whether a row was claimed.</returns>
    public bool OwnerDeblockUnit()
    {
        if (Volatile.Read(ref _abort) != 0)
        {
            return false;
        }

        var row = Interlocked.Increment(ref _nextDeblock) - 1;
        if (row >= Volatile.Read(ref _deblockRows))
        {
            return false;
        }

        SchedulerLedger.Spin(UnitTicks);
        Interlocked.Increment(ref _deblocked);
        return true;
    }

    /// <summary>Spins, never sleeping, until every deblock row is done or the picture was abandoned.</summary>
    /// <returns>False on timeout.</returns>
    public bool SpinUntilDeblocked() => SchedulerLedger.SpinUntil(() => Volatile.Read(ref _abort) != 0 || Volatile.Read(ref _deblocked) >= Volatile.Read(ref _deblockRows));

    /// <summary>Refuses new helpers and waits until every attached helper has left (owner).</summary>
    /// <param name="spin">Whether to spin without sleeping, as the encoder's owner does.</param>
    /// <returns>False on timeout.</returns>
    public bool Close(bool spin = false)
    {
        Interlocked.Or(ref _state, ClosedBit);
        return spin ? SchedulerLedger.SpinUntil(() => Attached == 0) : SchedulerLedger.WaitUntil(() => Attached == 0);
    }

    /// <inheritdoc/>
    public bool TryAttach(int version, long generation, int cap, out int worker)
    {
        worker = 0;
        if (Volatile.Read(ref AttachFaults) > 0 && Interlocked.Decrement(ref AttachFaults) >= 0)
        {
            throw new InvalidOperationException("Injected attach fault.");
        }

        if (_threadJob is not null)
        {
            _ledger.Violation("A helper attached while holding another attachment.");
        }

        if (version != Version)
        {
            Interlocked.Increment(ref RefusedVersion);
            return false;
        }

        var state = Volatile.Read(ref _state);
        while (true)
        {
            if ((state & ClosedBit) != 0)
            {
                Interlocked.Increment(ref RefusedClosed);
                return false;
            }

            if (state >= cap)
            {
                Interlocked.Increment(ref RefusedCap);
                return false;
            }

            var seen = Interlocked.CompareExchange(ref _state, state + 1, state);
            if (seen == state)
            {
                break;
            }

            state = seen;
        }

        // Once admitted to an open picture its generation cannot change until every helper has left.
        if (Volatile.Read(ref _generation) != generation)
        {
            Interlocked.Decrement(ref _state);
            Interlocked.Increment(ref RefusedGeneration);
            return false;
        }

        var mask = Volatile.Read(ref _mask);
        while (true)
        {
            var free = ~mask & 0x7FFF_FFFE;
            var bit = free & -free;
            var seen = Interlocked.CompareExchange(ref _mask, mask | bit, mask);
            if (seen == mask)
            {
                worker = System.Numerics.BitOperations.TrailingZeroCount(bit);
                break;
            }

            mask = seen;
        }

        var attached = state + 1;
        var max = Volatile.Read(ref _maxAttached);
        while (attached > max)
        {
            var seen = Interlocked.CompareExchange(ref _maxAttached, attached, max);
            if (seen == max)
            {
                break;
            }

            max = seen;
        }

        _threadJob = this;
        _threadWorker = worker;
        Interlocked.Increment(ref Attaches);
        if (!MeasureAllocations)
        {
            AttachGenerations.Enqueue(generation);
        }

        AttachedSignal.Set();
        return true;
    }

    /// <inheritdoc/>
    public int RunUnit(int worker)
    {
        if (_threadJob != this || _threadWorker != worker)
        {
            _ledger.Violation("A helper ran a unit of a job it is not attached to.");
        }

        if (MeasureAllocations)
        {
            var now = GC.GetAllocatedBytesForCurrentThread();
            if (_threadAllocated != 0 && Volatile.Read(ref _ledger.Measuring) != 0)
            {
                Interlocked.Add(ref _ledger.HelperAllocated, now - _threadAllocated);
                Interlocked.Increment(ref _ledger.HelperIntervals);
            }

            _threadAllocated = now;
        }

        if (UnitGate is { } gate)
        {
            StallReached.Set();
            if (!gate.Wait(SchedulerLedger.Patience))
            {
                _ledger.Violation("A stalled unit was never released.");
            }
        }

        if (Volatile.Read(ref _abort) != 0)
        {
            return -1;
        }

        var row = Interlocked.Increment(ref _next) - 1;
        if (row >= Volatile.Read(ref _rows))
        {
            return Volatile.Read(ref _deblockOpen) != 0 ? DeblockUnit() : -1;
        }

        if (ThrowAtHelperUnit != 0 && Interlocked.Increment(ref _helperUnits) == ThrowAtHelperUnit)
        {
            throw new InvalidOperationException("Injected unit fault.");
        }

        SchedulerLedger.Spin(UnitTicks);
        Interlocked.Increment(ref _helperRows);
        Interlocked.Increment(ref _done);
        return RowWidth;
    }

    /// <summary>Claims and deblocks one row as an attached helper; a deblock row is charged no service.</summary>
    /// <returns>0 for a deblocked row, or -1 if none was claimable.</returns>
    private int DeblockUnit()
    {
        var row = Interlocked.Increment(ref _nextDeblock) - 1;
        if (row >= Volatile.Read(ref _deblockRows))
        {
            return -1;
        }

        if (ThrowOnDeblock)
        {
            throw new InvalidOperationException("Injected deblock fault.");
        }

        SchedulerLedger.Spin(UnitTicks);
        Interlocked.Increment(ref _helperDeblockRows);
        Interlocked.Increment(ref _deblocked);
        return 0;
    }

    /// <inheritdoc/>
    public void Fail(Exception error)
    {
        Interlocked.Increment(ref Failures);
        Interlocked.CompareExchange(ref _failure, error, null);
        Volatile.Write(ref _abort, 1);
    }

    /// <inheritdoc/>
    public void Detach(int worker)
    {
        if (_threadJob != this || _threadWorker != worker)
        {
            _ledger.Violation("A helper detached from a job it is not attached to.");
            return;
        }

        Interlocked.And(ref _mask, ~(1 << worker));
        Interlocked.Decrement(ref _state);
        _threadJob = null;
        _threadWorker = 0;
        Interlocked.Increment(ref Detaches);
    }
}

/// <summary>One slot's owner, driven by the test: register, publish, complete, deregister.</summary>
internal sealed class TestOwner
{
    /// <summary>The scheduler.</summary>
    private readonly H264WavefrontScheduler _scheduler;

    /// <summary>The ledger.</summary>
    private readonly SchedulerLedger _ledger;

    /// <summary>The cap.</summary>
    private readonly int _cap;

    /// <summary>Initializes a new instance of the <see cref="TestOwner"/> class.</summary>
    /// <param name="scheduler">The scheduler.</param>
    /// <param name="ledger">The ledger.</param>
    /// <param name="cap">The slot cap.</param>
    /// <param name="job">The job, or null for a new one.</param>
    public TestOwner(H264WavefrontScheduler scheduler, SchedulerLedger ledger, int cap, FakeSchedulerJob? job = null)
    {
        _scheduler = scheduler;
        _ledger = ledger;
        _cap = cap;
        Job = job ?? new FakeSchedulerJob(ledger);
    }

    /// <summary>Gets the job.</summary>
    public FakeSchedulerJob Job { get; }

    /// <summary>Gets the slot, or -1.</summary>
    public int Slot { get; private set; } = -1;

    /// <summary>Gets the slot version.</summary>
    public int Version { get; private set; }

    /// <summary>Gets the latest generation.</summary>
    public long Generation { get; private set; }

    /// <summary>Registers the owner and its slot.</summary>
    /// <returns>This owner.</returns>
    public TestOwner Register()
    {
        Assert.True(_scheduler.RegisterOwner());
        var registration = _scheduler.RegisterSlot(Job, _cap);
        Assert.Equal(WavefrontRegistrationOutcome.Registered, registration.Outcome);
        Slot = registration.Slot;
        Version = registration.Version;
        Job.Version = Version;
        _ledger.Jobs[(Slot, Version)] = Job;
        return this;
    }

    /// <summary>Opens and publishes the next picture.</summary>
    /// <param name="rows">The rows.</param>
    /// <param name="deblockRows">The deblock rows the owner opens after the code rows; 0 for none.</param>
    public void Publish(int rows, int deblockRows = 0)
    {
        Generation++;
        Job.Begin(Generation, rows, deblockRows);
        _scheduler.Publish(Slot, Version, Generation);
    }

    /// <summary>Opens the next picture without publishing it.</summary>
    /// <param name="rows">The rows.</param>
    public void BeginOnly(int rows)
    {
        Generation++;
        Job.Begin(Generation, rows);
    }

    /// <summary>Publishes the open picture.</summary>
    public void PostPublish() => _scheduler.Publish(Slot, Version, Generation);

    /// <summary>Optionally codes the remaining rows, waits for every row, closes the picture and unpublishes it.</summary>
    /// <param name="code">Whether the owner codes rows itself.</param>
    public void Complete(bool code)
    {
        if (code)
        {
            while (Job.OwnerUnit())
            {
            }
        }

        Assert.True(Job.WaitDone(), "the picture's rows completed");
        CloseAndUnpublish();
    }

    /// <summary>Closes the picture (waiting for attached helpers) and unpublishes it.</summary>
    public void CloseAndUnpublish()
    {
        Assert.True(Job.Close(), "attached helpers left the picture");
        _scheduler.Unpublish(Slot, Version, Generation);
    }

    /// <summary>Deregisters the slot and the owner.</summary>
    public void Deregister()
    {
        Assert.True(_scheduler.DeregisterSlot(Slot, Version));
        _ledger.Jobs.TryRemove((Slot, Version), out _);
        Assert.True(_scheduler.DeregisterOwner());
    }
}

/// <summary>A probe whose callbacks a test scripts; it can hold one helper at a chosen point outside the lock.</summary>
internal sealed class ScriptedProbe : IH264WavefrontSchedulerProbe
{
    /// <summary>The armed holds.</summary>
    private readonly List<Hold> _holds = [];

    /// <summary>The number of armed holds, read without the list lock.</summary>
    private int _armed;

    /// <summary>Gets the sections ended, by section.</summary>
    public int[] Sections { get; } = new int[16];

    /// <summary>Gets the sections that returned each instruction kind, for helper sections.</summary>
    public int[] Results { get; } = new int[8];

    /// <summary>Scheduler faults reported.</summary>
    public int SchedulerFaults;

    /// <summary>Job faults reported.</summary>
    public int JobFaults;

    /// <summary>Gets or sets an action run after each helper section (outside the lock).</summary>
    public Action<int, H264WavefrontSection, WavefrontInstructionKind>? AfterSection { get; set; }

    /// <summary>Gets or sets an action run after each helper activity (outside the lock).</summary>
    public Action<int, H264WavefrontHelperActivity>? AfterActivity { get; set; }

    /// <summary>Arms a one-shot hold: the first helper reaching a matching point blocks until released.</summary>
    /// <param name="match">The point: a section result or an activity.</param>
    /// <returns>The hold.</returns>
    public Hold Arm(Func<int, H264WavefrontSection?, WavefrontInstructionKind?, H264WavefrontHelperActivity?, bool> match)
    {
        var hold = new Hold(match);
        lock (_holds)
        {
            _holds.Add(hold);
            Volatile.Write(ref _armed, _holds.Count);
        }

        return hold;
    }

    /// <inheritdoc/>
    public void OnSection(int helper, H264WavefrontSection section, WavefrontInstructionKind result, long requested, long acquired, long released, bool contended)
    {
        Interlocked.Increment(ref Sections[(int)section]);
        if (helper >= 0)
        {
            Interlocked.Increment(ref Results[(int)result]);
            AfterSection?.Invoke(helper, section, result);
            TryHold(helper, section, result, null);
        }
    }

    /// <inheritdoc/>
    public void OnMailAbsorbed(int helper, long latency)
    {
    }

    /// <inheritdoc/>
    public void OnHelperActivity(int helper, H264WavefrontHelperActivity activity, long ticks)
    {
        AfterActivity?.Invoke(helper, activity);
        TryHold(helper, null, null, activity);
    }

    /// <inheritdoc/>
    public void OnFault(int helper, Exception error, bool retired)
    {
        Interlocked.Increment(ref retired ? ref SchedulerFaults : ref JobFaults);
    }

    /// <summary>Blocks the helper if the armed hold matches.</summary>
    private void TryHold(int helper, H264WavefrontSection? section, WavefrontInstructionKind? result, H264WavefrontHelperActivity? activity)
    {
        if (Volatile.Read(ref _armed) == 0)
        {
            return;
        }

        Hold? taken = null;
        lock (_holds)
        {
            foreach (var hold in _holds)
            {
                if (hold.Match(helper, section, result, activity))
                {
                    taken = hold;
                    _holds.Remove(hold);
                    Volatile.Write(ref _armed, _holds.Count);
                    break;
                }
            }
        }

        if (taken is not null)
        {
            taken.Helper = helper;
            taken.Reached.Set();
            if (!taken.Released.Wait(SchedulerLedger.Patience))
            {
                throw new TimeoutException("The held helper was never released.");
            }
        }
    }

    /// <summary>A one-shot hold.</summary>
    /// <param name="match">The point.</param>
    internal sealed class Hold(Func<int, H264WavefrontSection?, WavefrontInstructionKind?, H264WavefrontHelperActivity?, bool> match)
    {
        /// <summary>Gets the point.</summary>
        public Func<int, H264WavefrontSection?, WavefrontInstructionKind?, H264WavefrontHelperActivity?, bool> Match { get; } = match;

        /// <summary>Gets an event set when a helper is held.</summary>
        public ManualResetEventSlim Reached { get; } = new(false);

        /// <summary>Gets the event that releases the helper.</summary>
        public ManualResetEventSlim Released { get; } = new(false);

        /// <summary>Gets or sets the held helper.</summary>
        public int Helper { get; set; } = -1;

        /// <summary>Waits until a helper is held.</summary>
        public void WaitReached() => Assert.True(Reached.Wait(SchedulerLedger.Patience), "a helper reached the hold point");

        /// <summary>Releases the helper.</summary>
        public void Release() => Released.Set();
    }
}

/// <summary>Allocator invariants checked under the scheduler lock while helpers run.</summary>
internal static class SchedulerChecks
{
    /// <summary>Checks I1, I3, I5 and I8 (job attachments against live grants); returns the first violation, or null.</summary>
    /// <param name="a">The allocator.</param>
    /// <param name="ledger">The ledger (jobs by live registration).</param>
    /// <returns>The violation, or null.</returns>
    public static string? Check(WavefrontAllocator a, SchedulerLedger ledger)
    {
        Span<int> granted = a.SlotCount <= 256 ? stackalloc int[a.SlotCount] : new int[a.SlotCount];
        Span<int> incoming = a.SlotCount <= 256 ? stackalloc int[a.SlotCount] : new int[a.SlotCount];
        var busy = 0;
        for (var h = 0; h < a.HelperCount; h++)
        {
            var x = a.GetHelper(h);
            switch (x.Status)
            {
                case WavefrontHelperStatus.Parked or WavefrontHelperStatus.Retired or WavefrontHelperStatus.Exited:
                    if (x.SourceSlot != -1 || x.DestinationSlot != -1)
                    {
                        return $"I3: helper {h} is {x.Status} with claims";
                    }

                    break;
                case WavefrontHelperStatus.Assigned:
                    if (x.SourceSlot < 0 || x.DestinationSlot != -1)
                    {
                        return $"I3: assigned helper {h} claims ({x.SourceSlot}, {x.DestinationSlot})";
                    }

                    busy++;
                    break;
                case WavefrontHelperStatus.Migrating:
                    if (x.SourceSlot < 0 || x.DestinationSlot < 0 || x.SourceSlot == x.DestinationSlot)
                    {
                        return $"I3: migrating helper {h} claims ({x.SourceSlot}, {x.DestinationSlot})";
                    }

                    busy++;
                    break;
            }

            if (x.SourceSlot >= 0 && Live(a, x.SourceSlot, x.SourceVersion))
            {
                granted[x.SourceSlot]++;
            }

            if (x.DestinationSlot >= 0 && Live(a, x.DestinationSlot, x.DestinationVersion))
            {
                incoming[x.DestinationSlot]++;
            }
        }

        if (busy != a.Busy || a.Busy > a.RunningHelpers)
        {
            return $"I5: busy {a.Busy}, helper records {busy}, running {a.RunningHelpers}";
        }

        for (var s = 0; s < a.SlotCount; s++)
        {
            var x = a.GetSlot(s);
            if (!x.Registered)
            {
                if (x.Granted != 0 || x.Incoming != 0 || x.Ticket != 0 || x.CarriedTicket != 0)
                {
                    return $"I5: deregistered slot {s} has counters";
                }

                continue;
            }

            if (x.Granted != granted[s] || x.Incoming != incoming[s])
            {
                return $"I5: slot {s} granted {x.Granted}/{granted[s]} incoming {x.Incoming}/{incoming[s]}";
            }

            if (x.Occupancy > x.Cap)
            {
                return $"I1: slot {s} occupancy {x.Occupancy} > cap {x.Cap}";
            }

            if (ledger.Jobs.TryGetValue((s, x.Version), out var job) && job.Attached > x.Granted)
            {
                return $"I8: slot {s} has {job.Attached} attached helpers but {x.Granted} grants";
            }
        }

        return null;
    }

    /// <summary>Returns whether a claim is live.</summary>
    private static bool Live(WavefrontAllocator a, int slot, int version)
    {
        var x = a.GetSlot(slot);
        return x.Registered && x.Version == version;
    }
}
