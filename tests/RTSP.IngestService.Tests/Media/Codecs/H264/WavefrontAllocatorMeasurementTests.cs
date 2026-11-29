// The allocator's Stage 3a cost gates: transitions allocate nothing once warm (asserted on every run), and the explicit
// micro-measurement of transition throughput and latency at representative slot and helper counts, up to 63 helpers.
// A steady-state driver plays every helper's side of the protocol without a model (attach always succeeds, every unit
// takes the lock) and toggles one owner's publication every few transitions, so the measured mix contains boundaries,
// moves, commits, aborts, detaches, wakes and absorptions. Run the measurement with
// --filter-class "*WavefrontAllocatorMeasurementTests" --explicit only.

using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using RTSP.IngestService.Media.Codecs.Video.H264.Encoder;

namespace RTSP.IngestService.Tests.Media.Codecs.H264;

/// <summary>The allocator measurement collection: timing and per-thread allocation counts must not share the machine with other tests.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class WavefrontAllocatorMeasurementGroup
{
    /// <summary>The collection name.</summary>
    public const string Name = "Wavefront allocator measurement";
}

/// <summary>Allocation gate and micro-measurements of the wavefront helper allocator.</summary>
[Collection(WavefrontAllocatorMeasurementGroup.Name)]
public sealed class WavefrontAllocatorMeasurementTests
{
    /// <summary>Gets the allocation-gate configurations: slots, helpers, cap, quantum, owner-event period.</summary>
    public static TheoryData<int, int, int, int, int> GateCases => new()
    {
        { 3, 4, 2, 2, 5 },
        { 16, 7, 4, 4, 7 },
        { 16, 63, 8, 4, 7 },
        { 1000, 63, 4, 4, 13 },
    };

    /// <summary>Gets the measured configurations: slots, helpers.</summary>
    public static TheoryData<int, int> MeasureCases => new()
    {
        { 1, 7 },
        { 4, 7 },
        { 16, 7 },
        { 16, 15 },
        { 16, 63 },
        { 64, 63 },
        { 1000, 63 },
    };

    /// <summary>Normal transitions allocate nothing after warm-up (10⁵ transitions per configuration).</summary>
    /// <param name="slots">The slot count.</param>
    /// <param name="helpers">The helper count.</param>
    /// <param name="cap">The per-slot cap.</param>
    /// <param name="quantum">The quantum.</param>
    /// <param name="ownerEvery">Transitions between owner publication toggles.</param>
    [Theory]
    [MemberData(nameof(GateCases))]
    public void SteadyStateTransitions_AllocateNothing(int slots, int helpers, int cap, int quantum, int ownerEvery)
    {
        var driver = new AllocatorDriver(slots, helpers, cap, quantum, ownerEvery);
        driver.Run(20_000);

        const int Transitions = 100_000;
        var before = GC.GetAllocatedBytesForCurrentThread();
        driver.Run(Transitions);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        WavefrontAllocatorTests.Report(string.Create(CultureInfo.InvariantCulture, $"allocation gate R={slots} N={helpers} cap={cap} Q={quantum} ownerEvery={ownerEvery}: {Transitions} transitions, {allocated} bytes allocated; mix {driver.Mix()}"));
        Assert.Equal(0, driver.Rejected);
        Assert.True(driver.Count(WavefrontInstructionKind.DetachThenCommit) > 0, "the mix contains moves");
        Assert.Equal(0, allocated);
    }

    /// <summary>Registration, deregistration, work changes, budget changes, retirement and shutdown allocate nothing after warm-up.</summary>
    [Fact]
    public void LifecycleTransitions_AllocateNothing()
    {
        var allocator = new WavefrontAllocator(16, 63, 32, 1, 4);
        Cycle(allocator, 100);

        const int Cycles = 20_000;
        var before = GC.GetAllocatedBytesForCurrentThread();
        Cycle(allocator, Cycles);
        for (var h = 0; h < 63; h++)
        {
            Assert.True(allocator.Retire(h));
        }

        allocator.Shutdown();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        WavefrontAllocatorTests.Report(string.Create(CultureInfo.InvariantCulture, $"allocation gate lifecycle: {Cycles} cycles of RegisterOwner, RegisterSlot, SetWork x2, Absorb x2, DeregisterSlot, DeregisterOwner; 63 retirements; shutdown: {allocated} bytes allocated"));
        Assert.Equal(0, allocated);

        static void Cycle(WavefrontAllocator allocator, int cycles)
        {
            Span<WavefrontSlotMail> mail = stackalloc WavefrontSlotMail[1];
            for (var i = 0; i < cycles; i++)
            {
                Assert.True(allocator.RegisterOwner());
                var registration = allocator.RegisterSlot(4);
                Assert.True(allocator.SetWork(registration.Slot, registration.Version, true));
                mail[0] = new WavefrontSlotMail(registration.Slot, registration.Version, i + 1, true);
                allocator.Absorb(mail);
                Assert.True(allocator.SetWork(registration.Slot, registration.Version, false));
                mail[0] = new WavefrontSlotMail(registration.Slot, registration.Version, i + 1, false);
                allocator.Absorb(mail);
                for (var h = 0; h < allocator.HelperCount; h++)
                {
                    var record = allocator.GetHelper(h);
                    if (record.Status == WavefrontHelperStatus.Assigned)
                    {
                        allocator.OnAttachFailed(h, record.Op);
                    }
                }

                Assert.True(allocator.DeregisterSlot(registration.Slot, registration.Version));
                Assert.True(allocator.DeregisterOwner());
            }
        }
    }

    /// <summary>
    /// Coalesced retry absorption (a newer generation over a published picture: the waiting ticket is carried and
    /// restored), mail naming a previous incarnation (ignored) and the wake of a helper granted while parked (its attach
    /// names the current generation) allocate nothing after warm-up.
    /// </summary>
    [Fact]
    public void CoalescedRetryAbsorption_AllocatesNothing()
    {
        const int Slots = 16;
        var allocator = new WavefrontAllocator(Slots, 63, Slots + 1, 0, 4);
        var versions = new int[Slots];
        var generations = new long[Slots];
        var mail = new WavefrontSlotMail[Slots];
        for (var s = 0; s < Slots; s++)
        {
            Assert.True(allocator.RegisterOwner());
            var registration = allocator.RegisterSlot(4);
            Assert.True(allocator.SetWork(registration.Slot, registration.Version, true));
            versions[s] = registration.Version;
            generations[s] = 1;
            mail[s] = new WavefrontSlotMail(s, registration.Version, 1, true);
        }

        allocator.Absorb(mail);
        Assert.Equal(1, allocator.Busy);
        Retry(allocator, versions, generations, 2_000);

        const int Cycles = 20_000;
        var before = GC.GetAllocatedBytesForCurrentThread();
        Retry(allocator, versions, generations, Cycles);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        WavefrontAllocatorTests.Report(string.Create(CultureInfo.InvariantCulture, $"allocation gate coalesced retry R={Slots}: {Cycles} cycles of coalesced republication Absorb, stale-incarnation Absorb and granted-while-parked OnWake; {allocated} bytes allocated"));
        Assert.Equal(0, allocated);

        static void Retry(WavefrontAllocator allocator, int[] versions, long[] generations, int cycles)
        {
            Span<WavefrontSlotMail> one = stackalloc WavefrontSlotMail[1];
            for (var i = 0; i < cycles; i++)
            {
                var s = i % versions.Length;
                var ticket = allocator.GetSlot(s).Ticket;
                generations[s]++;
                one[0] = new WavefrontSlotMail(s, versions[s], generations[s], true);
                allocator.Absorb(one);

                // Assert.True, not Assert.Equal: the generic comparer allocates on every call and would be measured.
                Assert.True(allocator.GetSlot(s).Ticket == ticket);
                Assert.True(allocator.GetSlot(s).Generation == generations[s]);

                one[0] = new WavefrontSlotMail(s, versions[s] - 1, generations[s] + 5, true);
                allocator.Absorb(one);
                Assert.True(allocator.GetSlot(s).Generation == generations[s]);

                var wake = allocator.OnWake(0);
                Assert.True(wake.Kind == WavefrontInstructionKind.Attach);
                Assert.True(wake.Generation == allocator.GetSlot(wake.Slot).Generation);
            }
        }
    }

    /// <summary>
    /// Measures transition throughput (untimed loop), per-transition latency (each call timed with the high-resolution
    /// timestamp) and allocated bytes at representative slot and helper counts.
    /// </summary>
    /// <param name="slots">The slot count R.</param>
    /// <param name="helpers">The helper count N.</param>
    [Theory(Explicit = true)]
    [MemberData(nameof(MeasureCases))]
    public void Measure_TransitionCost(int slots, int helpers)
    {
        var transitions = slots >= 1000 ? 300_000 : 1_000_000;
        var cap = Math.Max(2, Math.Min(8, helpers / Math.Max(1, slots / 2)));
        var driver = new AllocatorDriver(slots, helpers, cap, quantum: 4, ownerEvery: 7);
        driver.Run(50_000);

        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var start = Stopwatch.GetTimestamp();
        driver.Run(transitions);
        var elapsed = Stopwatch.GetElapsedTime(start);
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;

        var samples = new long[transitions];
        var timedAllocated = GC.GetAllocatedBytesForCurrentThread();
        driver.RunTimed(samples);
        timedAllocated = GC.GetAllocatedBytesForCurrentThread() - timedAllocated;
        Array.Sort(samples);
        var tick = 1e9 / Stopwatch.Frequency;
        double mean = 0;
        foreach (var s in samples)
        {
            mean += s;
        }

        mean = mean * tick / samples.Length;
        string P(double q) => (samples[Math.Min(samples.Length - 1, (int)(q * samples.Length))] * tick).ToString("F0", CultureInfo.InvariantCulture);

        var line = string.Create(
            CultureInfo.InvariantCulture,
            $"R={slots} N={helpers} cap={cap} Q=4 ownerEvery=7 {Configuration}: {transitions} transitions in {elapsed.TotalMilliseconds:F1} ms = {transitions / elapsed.TotalSeconds / 1e6:F2} M/s, {elapsed.TotalNanoseconds / transitions:F1} ns mean (untimed loop); timed: mean {mean:F1} ns, p50 {P(0.50)}, p90 {P(0.90)}, p99 {P(0.99)}, p99.9 {P(0.999)}, max {samples[^1] * tick:F0} ns (timer resolution {tick:F0} ns); allocated {allocated} B untimed, {timedAllocated} B timed ({(double)allocated / transitions:F3} B/transition); mix {driver.Mix()}; {Environment.ProcessorCount} logical processors, {RuntimeInformation.OSDescription}, {RuntimeInformation.FrameworkDescription}");
        WavefrontAllocatorTests.Report(line);
        if (Environment.GetEnvironmentVariable("RTSP_WAVEFRONT_ALLOCATOR_BENCHMARK_OUTPUT") is { Length: > 0 } path)
        {
            File.AppendAllText(path, line + Environment.NewLine);
        }

        Assert.Equal(0, driver.Rejected);
        Assert.Equal(0, allocated);
    }

    /// <summary>Gets the build configuration.</summary>
#if DEBUG
    private const string Configuration = "Debug";
#else
    private const string Configuration = "Release";
#endif

    /// <summary>Plays the helpers' and owners' side of the protocol against an allocator in steady state, allocating nothing.</summary>
    private sealed class AllocatorDriver
    {
        /// <summary>The allocator.</summary>
        private readonly WavefrontAllocator _allocator;

        /// <summary>Each helper's last instruction.</summary>
        private readonly WavefrontInstruction[] _last;

        /// <summary>Each helper's units since its quantum restarted.</summary>
        private readonly int[] _units;

        /// <summary>Each slot's published bit.</summary>
        private readonly bool[] _published;

        /// <summary>Each slot's generation.</summary>
        private readonly long[] _generation;

        /// <summary>Each slot's incarnation version.</summary>
        private readonly int[] _version;

        /// <summary>Mail scratch.</summary>
        private readonly WavefrontSlotMail[] _mail = new WavefrontSlotMail[1];

        /// <summary>Instruction counts by kind.</summary>
        private readonly long[] _counts = new long[8];

        /// <summary>Transitions between owner toggles, or 0.</summary>
        private readonly int _ownerEvery;

        /// <summary>The step counter.</summary>
        private long _step;

        /// <summary>Absorptions performed.</summary>
        private long _absorbs;

        /// <summary>Initializes a new instance of the <see cref="AllocatorDriver"/> class.</summary>
        /// <param name="slots">The slot count.</param>
        /// <param name="helpers">The helper count.</param>
        /// <param name="cap">The per-slot cap.</param>
        /// <param name="quantum">The quantum.</param>
        /// <param name="ownerEvery">Transitions between owner publication toggles.</param>
        public AllocatorDriver(int slots, int helpers, int cap, int quantum, int ownerEvery)
        {
            _allocator = new WavefrontAllocator(slots, helpers, slots + helpers, 0, quantum);
            _last = new WavefrontInstruction[helpers];
            _units = new int[helpers];
            _published = new bool[slots];
            _generation = new long[slots];
            _version = new int[slots];
            _ownerEvery = ownerEvery;
            var mail = new WavefrontSlotMail[slots];
            for (var s = 0; s < slots; s++)
            {
                Assert.True(_allocator.RegisterOwner());
                var registration = _allocator.RegisterSlot(cap);
                Assert.Equal(s, registration.Slot);
                Assert.True(_allocator.SetWork(s, registration.Version, true));
                _generation[s] = 1;
                _published[s] = true;
                _version[s] = registration.Version;
                mail[s] = new WavefrontSlotMail(s, registration.Version, 1, true);
            }

            _allocator.Absorb(mail);
            for (var h = 0; h < helpers; h++)
            {
                _last[h] = _allocator.OnWake(h);
            }
        }

        /// <summary>Gets the rejected calls (a correct driver makes none).</summary>
        public long Rejected => _counts[(int)WavefrontInstructionKind.Rejected];

        /// <summary>Returns the count of returned instructions of a kind.</summary>
        /// <param name="kind">The kind.</param>
        /// <returns>The count.</returns>
        public long Count(WavefrontInstructionKind kind) => _counts[(int)kind];

        /// <summary>Describes the instruction mix.</summary>
        /// <returns>The description.</returns>
        public string Mix() => string.Join(' ', Enum.GetValues<WavefrontInstructionKind>().Select(k => string.Create(CultureInfo.InvariantCulture, $"{k}={_counts[(int)k]}"))) + string.Create(CultureInfo.InvariantCulture, $" Absorb={_absorbs}");

        /// <summary>Runs transitions.</summary>
        /// <param name="transitions">The number.</param>
        public void Run(int transitions)
        {
            for (var i = 0; i < transitions; i++)
            {
                Step();
            }
        }

        /// <summary>Runs one transition per sample, recording each one's duration in timestamp ticks.</summary>
        /// <param name="samples">Receives the durations.</param>
        public void RunTimed(long[] samples)
        {
            for (var i = 0; i < samples.Length; i++)
            {
                var start = Stopwatch.GetTimestamp();
                Step();
                samples[i] = Stopwatch.GetTimestamp() - start;
            }
        }

        /// <summary>Performs one allocator transition.</summary>
        private void Step()
        {
            _step++;
            var a = _allocator;
            if (_ownerEvery > 0 && _step % _ownerEvery == 0)
            {
                var s = (int)(_step / _ownerEvery % _published.Length);
                if (!_published[s])
                {
                    _generation[s]++;
                }

                _published[s] = !_published[s];
                _mail[0] = new WavefrontSlotMail(s, _version[s], _generation[s], _published[s]);
                a.Absorb(_mail);
                _absorbs++;
                return;
            }

            var h = (int)(_step % _last.Length);
            var last = _last[h];
            WavefrontInstruction next;
            switch (last.Kind)
            {
                case WavefrontInstructionKind.Attach:
                    _units[h] = 1;
                    next = a.Reevaluate(h, last.Op, 16, 1, true);
                    break;
                case WavefrontInstructionKind.Stay:
                    _units[h] = last.ResetUnits ? 1 : _units[h] + 1;
                    next = a.Reevaluate(h, last.Op, 16, _units[h], true);
                    break;
                case WavefrontInstructionKind.DetachThenCommit:
                    next = a.CommitMove(h, last.Op);
                    break;
                case WavefrontInstructionKind.DetachThenReport:
                    next = a.OnDetached(h, last.Op, 0);
                    break;
                default:
                    next = a.OnWake(h);
                    break;
            }

            _counts[(int)next.Kind]++;
            _last[h] = next;
        }
    }
}
