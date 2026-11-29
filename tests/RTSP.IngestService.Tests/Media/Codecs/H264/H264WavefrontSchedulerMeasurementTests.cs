// Stage 3b measurements of the threaded wavefront scheduler with fake jobs: the hot-path allocation gate (helper loop
// and owner publication, no probe, as in production) and the explicit lock-occupancy qualification of design §3b
// (saturated allocator contention scenario and the further cases of the Stage 3b brief). The qualification records
// targets and results side by side; it never tunes or suppresses a result. Raw samples and summaries are written to
// the directory named by RTSP_WAVEFRONT_SCHEDULER_EVIDENCE_DIR when set.

using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using RTSP.IngestService.Media.Codecs.Video.H264.Encoder;

namespace RTSP.IngestService.Tests.Media.Codecs.H264;

/// <summary>Serializes the scheduler measurements: they time threads and must not share the machine with other tests.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class H264WavefrontSchedulerMeasurementGroup
{
    /// <summary>The collection name.</summary>
    public const string Name = "H.264 wavefront scheduler measurement";
}

/// <summary>Allocation gate and lock-occupancy qualification of the threaded wavefront scheduler.</summary>
[Collection(H264WavefrontSchedulerMeasurementGroup.Name)]
public sealed class H264WavefrontSchedulerMeasurementTests
{
    /// <summary>Rows per fake picture (design §3b).</summary>
    private const int PictureRows = 68;

    /// <summary>Gets a value indicating whether fake owners wait for helpers with sleeping waits (diagnostic) instead of spinning as the encoder's owner does.</summary>
    private static bool SleepingOwnerWaits => Environment.GetEnvironmentVariable("RTSP_WAVEFRONT_SCHEDULER_OWNER_WAIT") == "sleep";

    /// <summary>
    /// With no probe (production configuration), a helper allocates nothing between consecutive units — across fast-path
    /// units, sections, parking, waking, attaching and detaching — and owners allocate nothing in Publish and Unpublish.
    /// Construction and registration allocations are measured and reported separately.
    /// </summary>
    [Fact]
    public void HotPath_HelperLoopAndPublicationAllocateNothing()
    {
        const int Owners = 4;
        const int Warmup = 100;
        const int Measured = 400;
        var ledger = new SchedulerLedger();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var scheduler = new H264WavefrontScheduler(16, 7, 64, 0, 4);
        var construction = GC.GetAllocatedBytesForCurrentThread() - before;
        var priming = PrimeLock(scheduler);
        var jobs = Enumerable.Range(0, Owners).Select(_ => new FakeSchedulerJob(ledger, rowWidth: 4, unitTicks: H264WavefrontSchedulerTests.Ticks(20)) { MeasureAllocations = true }).ToArray();
        var registrations = new WavefrontSlotRegistration[Owners];
        before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < Owners; i++)
        {
            Assert.True(scheduler.RegisterOwner());
            registrations[i] = scheduler.RegisterSlot(jobs[i], 3);
        }

        var registration = GC.GetAllocatedBytesForCurrentThread() - before;
        for (var i = 0; i < Owners; i++)
        {
            Assert.True(registrations[i].Outcome == WavefrontRegistrationOutcome.Registered);
            jobs[i].Version = registrations[i].Version;
        }

        var ownerBytes = 0L;
        var publications = 0L;
        using var measuring = new Barrier(Owners + 1);
        using var measured = new Barrier(Owners + 1);
        var owners = Enumerable.Range(0, Owners).Select(i => new Thread(() =>
        {
            var job = jobs[i];
            var (slot, version) = (registrations[i].Slot, registrations[i].Version);
            var bytes = 0L;
            for (var p = 1; p <= Warmup + Measured; p++)
            {
                if (p == Warmup + 1)
                {
                    measuring.SignalAndWait();
                }

                job.Begin(p, 20 + (p % 13));
                var start = GC.GetAllocatedBytesForCurrentThread();
                scheduler.Publish(slot, version, p);
                var mid = GC.GetAllocatedBytesForCurrentThread();
                if (p % 2 == 0)
                {
                    while (job.OwnerUnit())
                    {
                    }
                }

                Assert.True(job.WaitDone());
                Assert.True(job.Close());
                var end = GC.GetAllocatedBytesForCurrentThread();
                scheduler.Unpublish(slot, version, p);
                if (p > Warmup)
                {
                    bytes += mid - start + (GC.GetAllocatedBytesForCurrentThread() - end);
                    Interlocked.Increment(ref publications);
                }
            }

            Interlocked.Add(ref ownerBytes, bytes);
            measured.SignalAndWait();
        })).ToArray();
        foreach (var o in owners)
        {
            o.Start();
        }

        measuring.SignalAndWait(TestContext.Current.CancellationToken);
        Volatile.Write(ref ledger.Measuring, 1);
        measured.SignalAndWait(TestContext.Current.CancellationToken);
        Volatile.Write(ref ledger.Measuring, 0);
        foreach (var o in owners)
        {
            Assert.True(o.Join(SchedulerLedger.Patience));
        }

        before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < Owners; i++)
        {
            Assert.True(scheduler.DeregisterSlot(registrations[i].Slot, registrations[i].Version));
            Assert.True(scheduler.DeregisterOwner());
        }

        var deregistration = GC.GetAllocatedBytesForCurrentThread() - before;
        scheduler.Dispose();
        Assert.True(scheduler.Joined);
        Assert.True(ledger.Violations == 0, ledger.First);
        var helperBytes = Interlocked.Read(ref ledger.HelperAllocated);
        var intervals = Interlocked.Read(ref ledger.HelperIntervals);
        var helperRows = jobs.Sum(j => j.HelperRows);
        H264WavefrontSchedulerTests.Report($"allocation gate {H264WavefrontSchedulerTests.Configuration}: helper inter-unit intervals {intervals}, helper bytes {helperBytes}; owner publications+unpublications {publications * 2}, owner bytes {ownerBytes}; helper rows {helperRows}; construction (16 slots, 7 helpers, threads started) {construction} B; first blocking lock acquisition (lazy runtime waiter, primed before measuring) {priming} B; registration of {Owners} owners+slots {registration} B; deregistration {deregistration} B");
        Assert.True(intervals > 1_000, $"only {intervals} helper intervals measured");
        Assert.True(helperBytes == 0, $"helpers allocated {helperBytes} bytes in {intervals} intervals");
        Assert.True(ownerBytes == 0, $"owners allocated {ownerBytes} bytes in Publish/Unpublish");
    }

    /// <summary>
    /// The runtime's <see cref="Lock"/> allocates on the first acquisition that has to block (it creates its waiter event
    /// lazily) and never again; this is the only allocation a scheduler section can make, once per scheduler.
    /// </summary>
    [Fact]
    public void Lock_FirstBlockingAcquisitionAllocatesOnceOnly()
    {
        var gate = new Lock();
        var bytes = new long[3];
        for (var round = 0; round < bytes.Length; round++)
        {
            using var started = new ManualResetEventSlim(false);
            var r = round;
            var contender = new Thread(() =>
            {
                Assert.True(gate.TryEnter() is false);
                var before = GC.GetAllocatedBytesForCurrentThread();
                started.Set();
                gate.Enter();
                bytes[r] = GC.GetAllocatedBytesForCurrentThread() - before;
                gate.Exit();
            });
            gate.Enter();
            contender.Start();
            Assert.True(started.Wait(SchedulerLedger.Patience, TestContext.Current.CancellationToken));

            // Hold well past the runtime's spin phase so the contender blocks.
            SchedulerLedger.Spin(Stopwatch.Frequency / 20);
            gate.Exit();
            Assert.True(contender.Join(SchedulerLedger.Patience));
        }

        H264WavefrontSchedulerTests.Report($"Lock first blocking acquisition {H264WavefrontSchedulerTests.Configuration}: {string.Join(", ", bytes)} bytes on rounds 1..{bytes.Length}");
        Assert.True(bytes[0] > 0, "the first blocking acquisition allocates");
        Assert.True(bytes[1] == 0 && bytes[2] == 0, $"later blocking acquisitions allocated {bytes[1]} and {bytes[2]} bytes");
    }

    /// <summary>
    /// Lock-occupancy qualification (explicit; Release): the design §3b saturated scenario (S1 ordinary attached, S2
    /// continuously urgent with P = 12 &gt; H = 7, 1.1 ms and 0.25 ms rows, 68-row pictures, churn every 50 ms) plus idle,
    /// normal, concurrent publication, aligned boundaries, migration and abort, and the 16/64/1000-slot registries, each
    /// against the static-assignment baseline and an owner alone. Results are recorded, never asserted against targets.
    /// </summary>
    [Fact(Explicit = true)]
    public void LockOccupancy_Qualification()
    {
        var seconds = double.Parse(Environment.GetEnvironmentVariable("RTSP_WAVEFRONT_SCHEDULER_SECONDS") ?? "10", CultureInfo.InvariantCulture);
        var repetitions = int.Parse(Environment.GetEnvironmentVariable("RTSP_WAVEFRONT_SCHEDULER_REPETITIONS") ?? "3", CultureInfo.InvariantCulture);
        var directory = Environment.GetEnvironmentVariable("RTSP_WAVEFRONT_SCHEDULER_EVIDENCE_DIR");
        var output = new Output(directory);
        var qos = "not requested";
        if (Environment.GetEnvironmentVariable("RTSP_WAVEFRONT_SCHEDULER_HIGH_QOS") == "1" && OperatingSystem.IsWindows())
        {
            var state = new PowerThrottlingState { Version = 1, ControlMask = 1, StateMask = 0 };
            qos = SetProcessInformation(Process.GetCurrentProcess().Handle, 4, ref state, Marshal.SizeOf<PowerThrottlingState>())
                ? "execution-speed throttling disabled for the process (SetProcessInformation ProcessPowerThrottling)"
                : string.Create(CultureInfo.InvariantCulture, $"opt-out failed, error {Marshal.GetLastPInvokeError()}");
        }

        Output.Line($"power throttling: {qos}");
        Output.Line($"hardware: {Environment.ProcessorCount} logical processors, {RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture}; runtime {RuntimeInformation.FrameworkDescription}; Stopwatch {Stopwatch.Frequency} Hz; server GC {System.Runtime.GCSettings.IsServerGC}; configuration {H264WavefrontSchedulerTests.Configuration}");
        Output.Line($"settings: {seconds} s measured per run after 1 s warm-up, {repetitions} repetitions, {PictureRows} rows per picture, Q 4, processorCount input 64 (H = min(64 - owners, helpers)), churn seed 3b");

        foreach (var slots in new[] { 16, 64, 256, 1_000 })
        {
            var (warm, cold) = AllocatorDecisionCost(slots, 2_000);
            Output.Line(string.Create(CultureInfo.InvariantCulture, $"isolation: one allocator Reevaluate decision (S2 state: 12 published slots at cap 3, 7 helpers assigned, urgent; slots-12 idle registered), single thread, R={slots}: warm p50 {warm.P50:F3} us p99 {warm.P99:F3} us; cache-evicted p50 {cold.P50:F3} us p99 {cold.P99:F3} us ({2_000} samples each)"));
        }

        var units = new[] { 1_100.0, 250.0 };
        foreach (var unit in units)
        {
            output.OwnerAlone(unit, RunOwnerAlone(unit, seconds));
        }

        var variants = new List<Variant>
        {
            new("idle", 16, 7, 0, 3, 1_100, ChurnKind.None, Aligned: false),
            new("normal-S1-1.1ms", 16, 7, 3, 3, 1_100, ChurnKind.Republish, Aligned: false),
            new("normal-S1-0.25ms", 16, 7, 3, 3, 250, ChurnKind.Republish, Aligned: false),
            new("saturated-S2-1.1ms", 16, 7, 12, 3, 1_100, ChurnKind.Replace, Aligned: false),
            new("urgent-S2-0.25ms", 16, 7, 12, 3, 250, ChurnKind.Replace, Aligned: false),
            new("concurrent-publication-12x1-0.25ms", 16, 7, 12, 1, 250, ChurnKind.None, Aligned: true),
            new("aligned-boundaries-7x1-0.25ms", 16, 7, 7, 1, 250, ChurnKind.None, Aligned: true),
            new("migration-abort-S2-0.25ms-churn5ms", 16, 7, 12, 3, 250, ChurnKind.ReplaceFast, Aligned: false),
            new("churn-S1-1.1ms-register", 16, 7, 3, 3, 1_100, ChurnKind.Replace, Aligned: false),
            new("slots64-S2-1.1ms", 64, 7, 12, 3, 1_100, ChurnKind.Replace, Aligned: false),
            new("slots256-S2-1.1ms", 256, 7, 12, 3, 1_100, ChurnKind.Replace, Aligned: false),
            new("slots1000-S2-1.1ms", 1_000, 7, 12, 3, 1_100, ChurnKind.Replace, Aligned: false),
        };
        var only = Environment.GetEnvironmentVariable("RTSP_WAVEFRONT_SCHEDULER_VARIANTS")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Output.Line($"owner waits: {(SleepingOwnerWaits ? "sleeping (SpinWait.SpinOnce(20), may Thread.Sleep(1); diagnostic)" : "spinning (SpinWait.SpinOnce(-1), as H264WavefrontJob.Close)")}; variants: {(only is null ? "all" : string.Join(' ', only))}");
        foreach (var variant in variants.Where(v => only is null || only.Contains(v.Name)))
        {
            for (var r = 1; r <= repetitions; r++)
            {
                var scheduled = Run(variant, r, seconds, staticBaseline: false, output);
                var baseline = variant.Sessions == 0 ? null : Run(variant, r, seconds, staticBaseline: true, output);
                output.Result(variant, r, scheduled, baseline);
            }
        }

        output.Close();
    }

    /// <summary><c>SetProcessInformation</c>, used only to opt the measurement process out of execution-speed power throttling.</summary>
    /// <param name="process">The process handle.</param>
    /// <param name="informationClass">The information class (4: <c>ProcessPowerThrottling</c>).</param>
    /// <param name="information">The throttling state.</param>
    /// <param name="size">The state size.</param>
    /// <returns>Whether the call succeeded.</returns>
    [DllImport("kernel32", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessInformation(nint process, int informationClass, ref PowerThrottlingState information, int size);

    /// <summary>
    /// Times one allocator decision (helper 0's quantum-end Reevaluate in the S2 state) on fresh clones of a prepared
    /// allocator: warm (the clone was just copied, so its slots are cached) and after evicting the caches with a 64 MiB sweep.
    /// </summary>
    private static ((double P50, double P99) Warm, (double P50, double P99) Cold) AllocatorDecisionCost(int slots, int samples)
    {
        const int Sessions = 12;
        var a = new WavefrontAllocator(slots, 7, 64, 0, 4);
        var mail = new WavefrontSlotMail[Sessions];
        for (var i = 0; i < Sessions; i++)
        {
            Assert.True(a.RegisterOwner());
        }

        for (var s = 0; s < slots; s++)
        {
            var registration = a.RegisterSlot(3);
            Assert.True(registration.Outcome == WavefrontRegistrationOutcome.Registered);
            if (s >= slots - Sessions)
            {
                mail[s - (slots - Sessions)] = new WavefrontSlotMail(s, registration.Version, 1, true);
            }
        }

        a.Absorb(mail);
        foreach (var m in mail)
        {
            Assert.True(a.SetWork(m.Slot, m.Version, true));
        }

        for (var h = 0; h < 7; h++)
        {
            Assert.True(a.OnWake(h).Kind == WavefrontInstructionKind.Attach);
        }

        Assert.True(a.Urgent);
        var sweep = new byte[64 << 20];
        var warm = new long[samples];
        var cold = new long[samples];
        for (var i = 0; i < samples * 2; i++)
        {
            var c = a.Clone();
            var evict = (i & 1) != 0;
            if (evict)
            {
                for (var b = 0; b < sweep.Length; b += 64)
                {
                    sweep[b]++;
                }
            }

            var start = Stopwatch.GetTimestamp();
            var result = c.Reevaluate(0, c.GetHelper(0).Op, 4, 4, true);
            var elapsed = Stopwatch.GetTimestamp() - start;
            Assert.True(result.Kind != WavefrontInstructionKind.Rejected);
            (evict ? cold : warm)[i >> 1] = elapsed;
        }

        Array.Sort(warm);
        Array.Sort(cold);
        double Us(long[] sorted, double q) => sorted[Math.Clamp((int)Math.Ceiling(q * sorted.Length) - 1, 0, sorted.Length - 1)] * 1e6 / Stopwatch.Frequency;
        return ((Us(warm, 0.5), Us(warm, 0.99)), (Us(cold, 0.5), Us(cold, 0.99)));
    }

    /// <summary>Forces one blocking acquisition of the scheduler lock (an owner section blocked behind a held lock) and returns the bytes it allocated.</summary>
    private static long PrimeLock(H264WavefrontScheduler scheduler)
    {
        var bytes = 0L;
        using var started = new ManualResetEventSlim(false);
        var contender = new Thread(() =>
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            started.Set();
            Assert.True(scheduler.RegisterOwner());
            bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(scheduler.DeregisterOwner());
        });
        scheduler.Inspect(_ =>
        {
            contender.Start();
            Assert.True(started.Wait(SchedulerLedger.Patience));
            SchedulerLedger.Spin(Stopwatch.Frequency / 20);
            return 0;
        });
        Assert.True(contender.Join(SchedulerLedger.Patience));
        return bytes;
    }

    /// <summary>Codes 68-row pictures as a lone owner (no scheduler, no helpers) and returns rows per second of coding time.</summary>
    private static double RunOwnerAlone(double unitMicroseconds, double seconds)
    {
        var job = new FakeSchedulerJob(new SchedulerLedger(), unitTicks: H264WavefrontSchedulerTests.Ticks(unitMicroseconds));
        var rows = 0L;
        var coding = 0L;
        var end = Stopwatch.GetTimestamp() + (long)(seconds * Stopwatch.Frequency);
        for (var g = 1L; Stopwatch.GetTimestamp() < end; g++)
        {
            job.Begin(g, PictureRows);
            var start = Stopwatch.GetTimestamp();
            while (job.OwnerUnit())
            {
                rows++;
            }

            coding += Stopwatch.GetTimestamp() - start;
            job.Close();
        }

        return rows * (double)Stopwatch.Frequency / coding;
    }

    /// <summary>Runs one variant once, scheduled or with static helper assignment.</summary>
    private static RunResult Run(Variant v, int repetition, double seconds, bool staticBaseline, Output output)
    {
        var ledger = new SchedulerLedger();
        var unitTicks = H264WavefrontSchedulerTests.Ticks(v.UnitMicroseconds);
        var probe = staticBaseline ? null : new RecordingProbe(4_000_000, v.Helpers);
        var scheduler = staticBaseline ? null : new H264WavefrontScheduler(v.Slots, v.Helpers, 64, 0, 4, probe);
        var idleSlots = v.Slots - v.Sessions;
        if (scheduler is not null && v.Sessions > 0)
        {
            for (var i = 0; i < idleSlots; i++)
            {
                Assert.True(scheduler.RegisterSlot(new FakeSchedulerJob(ledger), 1).Outcome == WavefrontRegistrationOutcome.Registered);
            }
        }

        var seats = new Seat[v.Sessions];
        var stop = 0;
        var recording = 0;
        using var ready = new CountdownEvent(v.Sessions);
        using var alignedStart = v.Aligned && v.Sessions > 0 ? new Barrier(v.Sessions) : null;
        var owners = new Thread[v.Sessions];
        for (var i = 0; i < v.Sessions; i++)
        {
            var seat = seats[i] = new Seat();
            var index = i;
            owners[i] = new Thread(() => OwnerLoop(seat, index, v, unitTicks, ledger, scheduler, ready, alignedStart, ref stop, ref recording)) { IsBackground = true, Name = $"owner {i}" };
        }

        var helpers = new Thread[staticBaseline ? v.Helpers : 0];
        for (var h = 0; h < helpers.Length; h++)
        {
            var seatIndex = StaticSeat(h, v);
            helpers[h] = new Thread(() => StaticHelperLoop(seats, seatIndex, v.Cap, ref stop, ref recording)) { IsBackground = true, Name = $"static helper {h}" };
        }

        foreach (var o in owners)
        {
            o.Start();
        }

        Assert.True(ready.Wait(SchedulerLedger.Patience, TestContext.Current.CancellationToken));
        foreach (var h in helpers)
        {
            h.Start();
        }

        using var churnStop = new ManualResetEventSlim(false);
        var replacements = 0;
        var churn = new Thread(() =>
        {
            var random = new Random(0x3b + repetition);
            var period = v.Churn == ChurnKind.ReplaceFast ? 5 : 50;
            while (!churnStop.Wait(period))
            {
                if (v.Churn is ChurnKind.Replace or ChurnKind.ReplaceFast)
                {
                    Volatile.Write(ref seats[random.Next(seats.Length)].ReplaceRequested, 1);
                    Interlocked.Increment(ref replacements);
                }
            }
        })
        { IsBackground = true };
        churn.Start();

        // Warm-up, then the measured window.
        using var window = new ManualResetEventSlim(false);
        window.Wait(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        var gcBefore = (GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
        var helperRowsBefore = seats.Sum(s => s.HelperRows());
        if (probe is not null)
        {
            probe.Start();
        }

        Volatile.Write(ref recording, 1);
        var started = Stopwatch.GetTimestamp();
        window.Wait(TimeSpan.FromSeconds(seconds), TestContext.Current.CancellationToken);
        Volatile.Write(ref recording, 0);
        probe?.Stop();
        var elapsed = Stopwatch.GetTimestamp() - started;
        var helperRows = seats.Sum(s => s.HelperRows()) - helperRowsBefore;
        var gcAfter = (GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
        churnStop.Set();
        churn.Join();
        Volatile.Write(ref stop, 1);
        foreach (var o in owners)
        {
            Assert.True(o.Join(SchedulerLedger.Patience));
        }

        foreach (var h in helpers)
        {
            Assert.True(h.Join(SchedulerLedger.Patience));
        }

        var invariant = scheduler?.Inspect(a => SchedulerChecks.Check(a, ledger));
        scheduler?.Dispose();
        Assert.True(scheduler is null || scheduler.Joined);
        Assert.True(ledger.Violations == 0, ledger.First);
        Assert.Null(invariant);
        var result = new RunResult(
            Seconds: elapsed / (double)Stopwatch.Frequency,
            UnitTicks: unitTicks,
            OwnerRows: seats.Sum(s => s.OwnerRows),
            OwnerCodingTicks: seats.Sum(s => s.OwnerCodingTicks),
            OwnerDoneWaitTicks: seats.Sum(s => s.DoneWaitTicks),
            OwnerCloseWaitTicks: seats.Sum(s => s.CloseWaitTicks),
            HelperRows: helperRows,
            Pictures: seats.Sum(s => s.Pictures),
            SeatHelperRows: [.. seats.Select(s => (double)s.WindowHelperRows)],
            Replacements: replacements,
            Collections: (gcAfter.Item1 - gcBefore.Item1, gcAfter.Item2 - gcBefore.Item2, gcAfter.Item3 - gcBefore.Item3),
            Probe: probe,
            SchedulerFaults: scheduler?.SchedulerFaults ?? 0,
            JobFaults: scheduler?.JobFaults ?? 0);
        output.Raw(v, repetition, result);
        return result;
    }

    /// <summary>The seat a static helper serves: helpers spread round-robin over the sessions (every variant has helpers &lt;= sessions x cap).</summary>
    private static int StaticSeat(int helper, Variant v) => v.Sessions == 0 ? -1 : helper % v.Sessions;

    /// <summary>An owner: registers, then publishes, codes and completes pictures until stopped, replacing its session on request.</summary>
    private static void OwnerLoop(Seat seat, int index, Variant v, long unitTicks, SchedulerLedger ledger, H264WavefrontScheduler? scheduler, CountdownEvent ready, Barrier? aligned, ref int stop, ref int recording)
    {
        var owner = NewSession(seat, v, unitTicks, ledger, scheduler);
        ready.Signal();
        var generation = 0L;
        while (Volatile.Read(ref stop) == 0)
        {
            if (Interlocked.Exchange(ref seat.ReplaceRequested, 0) != 0)
            {
                if (scheduler is not null)
                {
                    owner!.Deregister();
                }

                seat.RetiredHelperRows += seat.Job.HelperRows;
                owner = NewSession(seat, v, unitTicks, ledger, scheduler);
                generation = 0;
            }

            aligned?.SignalAndWait(SchedulerLedger.Patience);
            if (Volatile.Read(ref stop) != 0)
            {
                break;
            }

            var job = seat.Job;
            var record = Volatile.Read(ref recording) != 0;
            var helperRows = job.HelperRows;
            generation++;
            job.Begin(generation, v.Aligned ? PictureRows * 4 : PictureRows);
            var start = Stopwatch.GetTimestamp();
            scheduler?.Publish(owner!.Slot, owner.Version, generation);
            var rows = 0;
            while (job.OwnerUnit())
            {
                rows++;
            }

            var coded = Stopwatch.GetTimestamp();
            _ = SleepingOwnerWaits ? job.WaitDone() : job.SpinUntilDone();
            var done = Stopwatch.GetTimestamp();
            job.Close(spin: !SleepingOwnerWaits);
            var closed = Stopwatch.GetTimestamp();
            scheduler?.Unpublish(owner!.Slot, owner.Version, generation);
            if (record)
            {
                seat.OwnerRows += rows;
                seat.OwnerCodingTicks += coded - start;
                seat.DoneWaitTicks += done - coded;
                seat.CloseWaitTicks += closed - done;
                seat.Pictures++;
                seat.WindowHelperRows += job.HelperRows - helperRows;
            }
        }

        aligned?.RemoveParticipant();
        if (scheduler is not null)
        {
            owner!.Deregister();
        }
    }

    /// <summary>Creates and registers a new session in a seat.</summary>
    private static TestOwner? NewSession(Seat seat, Variant v, long unitTicks, SchedulerLedger ledger, H264WavefrontScheduler? scheduler)
    {
        var job = new FakeSchedulerJob(ledger, rowWidth: 1, unitTicks: unitTicks) { MeasureAllocations = true };
        if (scheduler is null)
        {
            job.Version = 1;
            Volatile.Write(ref seat.JobField, job);
            return null;
        }

        var owner = new TestOwner(scheduler, ledger, v.Cap, job).Register();
        Volatile.Write(ref seat.JobField, job);
        return owner;
    }

    /// <summary>A static helper: always serves the same seat, attaching to each picture with no allocator.</summary>
    private static void StaticHelperLoop(Seat[] seats, int seat, int cap, ref int stop, ref int recording)
    {
        if (seat < 0)
        {
            return;
        }

        var spin = default(SpinWait);
        while (Volatile.Read(ref stop) == 0)
        {
            var job = seats[seat].Job;
            if (job.HasClaimableWork && job.TryAttach(job.Version, job.Generation, cap, out var worker))
            {
                while (job.RunUnit(worker) >= 0)
                {
                }

                job.Detach(worker);
                spin.Reset();
            }
            else
            {
                spin.SpinOnce(-1);
            }
        }
    }

    /// <summary>How sessions churn.</summary>
    private enum ChurnKind
    {
        /// <summary>No churn; pictures are republished back to back.</summary>
        None,

        /// <summary>Owners republish a new generation at each picture end (no registration churn).</summary>
        Republish,

        /// <summary>Republish, plus one session replaced (deregister, register, publish) every 50 ms.</summary>
        Replace,

        /// <summary>Republish, plus one session replaced every 5 ms (migration aborts).</summary>
        ReplaceFast,
    }

    /// <summary><c>PROCESS_POWER_THROTTLING_STATE</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct PowerThrottlingState
    {
        /// <summary>The structure version (1).</summary>
        public uint Version;

        /// <summary>The policies controlled (1: execution speed).</summary>
        public uint ControlMask;

        /// <summary>The policies enabled (0: throttling off).</summary>
        public uint StateMask;
    }

    /// <summary>A measured variant.</summary>
    private sealed record Variant(string Name, int Slots, int Helpers, int Sessions, int Cap, double UnitMicroseconds, ChurnKind Churn, bool Aligned);

    /// <summary>One run's results.</summary>
    private sealed record RunResult(
        double Seconds,
        long UnitTicks,
        long OwnerRows,
        long OwnerCodingTicks,
        long OwnerDoneWaitTicks,
        long OwnerCloseWaitTicks,
        long HelperRows,
        long Pictures,
        double[] SeatHelperRows,
        int Replacements,
        (int Gen0, int Gen1, int Gen2) Collections,
        RecordingProbe? Probe,
        int SchedulerFaults,
        int JobFaults);

    /// <summary>A session seat: one owner thread whose session may be replaced.</summary>
    private sealed class Seat
    {
        /// <summary>The current job.</summary>
        public FakeSchedulerJob? JobField;

        /// <summary>Nonzero when the churn asks the owner to replace its session.</summary>
        public int ReplaceRequested;

        /// <summary>Owner-coded rows in the window.</summary>
        public long OwnerRows;

        /// <summary>Owner coding time in the window.</summary>
        public long OwnerCodingTicks;

        /// <summary>Pictures completed in the window.</summary>
        public long Pictures;

        /// <summary>Owner time waiting for helpers' last rows in the window.</summary>
        public long DoneWaitTicks;

        /// <summary>Owner time closing (waiting for attached helpers to leave) in the window.</summary>
        public long CloseWaitTicks;

        /// <summary>Helper-coded rows of pictures completed in the window.</summary>
        public long WindowHelperRows;

        /// <summary>Helper rows of replaced sessions.</summary>
        public long RetiredHelperRows;

        /// <summary>Gets the current job.</summary>
        public FakeSchedulerJob Job => Volatile.Read(ref JobField)!;

        /// <summary>Returns helper rows of every session of this seat so far.</summary>
        public long HelperRows() => Volatile.Read(ref RetiredHelperRows) + (Volatile.Read(ref JobField)?.HelperRows ?? 0);
    }

    /// <summary>A probe recording every section and activity into preallocated storage, outside the scheduler lock.</summary>
    internal sealed class RecordingProbe : IH264WavefrontSchedulerProbe
    {
        /// <summary>Hold durations (released - acquired), ticks.</summary>
        public readonly long[] Holds;

        /// <summary>Request-to-release durations, ticks.</summary>
        public readonly long[] Latencies;

        /// <summary>Contended wait (acquired - requested) or -1.</summary>
        public readonly long[] Waits;

        /// <summary>The helper of each section, or -1.</summary>
        public readonly sbyte[] Helpers;

        /// <summary>The section kind.</summary>
        public readonly byte[] Kinds;

        /// <summary>The section result.</summary>
        public readonly byte[] Results;

        /// <summary>Request timestamps.</summary>
        public readonly long[] Requested;

        /// <summary>Publication latencies (mailbox write to absorption), ticks.</summary>
        public readonly long[] Mail;

        /// <summary>Per helper: ticks by activity (Unit, Attach, Detach, Parked) and decision wait.</summary>
        public readonly long[] ActivityTicks;

        /// <summary>Per helper: counts by activity.</summary>
        public readonly long[] ActivityCounts;

        /// <summary>Per helper: summed request-to-release ticks of helper sections (waiting for a decision).</summary>
        public readonly long[] DecisionTicks;

        /// <summary>Sections recorded (may exceed capacity).</summary>
        private int _count;

        /// <summary>Publication latencies recorded (may exceed capacity).</summary>
        private int _mailCount;

        /// <summary>1 while recording.</summary>
        private int _recording;

        /// <summary>Initializes a new instance of the <see cref="RecordingProbe"/> class.</summary>
        public RecordingProbe(int capacity, int helpers)
        {
            Holds = new long[capacity];
            Latencies = new long[capacity];
            Waits = new long[capacity];
            Helpers = new sbyte[capacity];
            Kinds = new byte[capacity];
            Results = new byte[capacity];
            Requested = new long[capacity];
            Mail = new long[capacity];
            ActivityTicks = new long[helpers * 4];
            ActivityCounts = new long[helpers * 4];
            DecisionTicks = new long[helpers];
        }

        /// <summary>Gets the sections recorded within capacity.</summary>
        public int Count => Math.Min(Volatile.Read(ref _count), Holds.Length);

        /// <summary>Gets the sections lost to capacity.</summary>
        public int Overflow => Math.Max(0, Volatile.Read(ref _count) - Holds.Length);

        /// <summary>Gets the publication latencies recorded within capacity.</summary>
        public int MailCount => Math.Min(Volatile.Read(ref _mailCount), Mail.Length);

        /// <summary>Starts recording.</summary>
        public void Start() => Volatile.Write(ref _recording, 1);

        /// <summary>Stops recording.</summary>
        public void Stop() => Volatile.Write(ref _recording, 0);

        /// <inheritdoc/>
        public void OnSection(int helper, H264WavefrontSection section, WavefrontInstructionKind result, long requested, long acquired, long released, bool contended)
        {
            if (Volatile.Read(ref _recording) == 0)
            {
                return;
            }

            var i = Interlocked.Increment(ref _count) - 1;
            if (helper >= 0)
            {
                DecisionTicks[helper] += released - requested;
            }

            if (i >= Holds.Length)
            {
                return;
            }

            Holds[i] = released - acquired;
            Latencies[i] = released - requested;
            Waits[i] = contended ? acquired - requested : -1;
            Helpers[i] = (sbyte)helper;
            Kinds[i] = (byte)section;
            Results[i] = (byte)result;
            Requested[i] = requested;
        }

        /// <inheritdoc/>
        public void OnMailAbsorbed(int helper, long latency)
        {
            if (Volatile.Read(ref _recording) == 0)
            {
                return;
            }

            var i = Interlocked.Increment(ref _mailCount) - 1;
            if (i < Mail.Length)
            {
                Mail[i] = latency;
            }
        }

        /// <inheritdoc/>
        public void OnHelperActivity(int helper, H264WavefrontHelperActivity activity, long ticks)
        {
            if (Volatile.Read(ref _recording) == 0)
            {
                return;
            }

            ActivityTicks[(helper * 4) + (int)activity] += ticks;
            ActivityCounts[(helper * 4) + (int)activity]++;
        }

        /// <inheritdoc/>
        public void OnFault(int helper, Exception error, bool retired)
        {
        }
    }

    /// <summary>Writes summaries, raw samples and the results table.</summary>
    private sealed class Output(string? directory)
    {
        /// <summary>Owner-alone rows per second, by unit.</summary>
        private readonly Dictionary<double, double> _ownerAlone = [];

        /// <summary>The summary CSV.</summary>
        private readonly StringBuilder _csv = new("variant,repetition,unit_us,slots,helpers,sessions,cap,seconds,acquisitions,acq_per_s,acq_per_helper_unit,total_hold_ms,mean_hold_us,median_hold_us,p95_hold_us,p99_hold_us,max_hold_us,occupancy_pct,contended,contended_wait_p50_us,contended_wait_p99_us,contended_wait_max_us,decision_p50_us,decision_p99_us,decision_max_us,helper_useful_pct,helper_decision_wait_pct,helper_attach_detach_pct,helper_parked_pct,mail_count,mail_p50_us,mail_p99_us,mail_max_us,owner_rows_per_s_coding,owner_alone_rows_per_s,owner_progress_ratio,static_owner_progress_ratio,pictures,throughput_rows_per_s,static_rows_per_s,throughput_ratio,helper_rows,static_helper_rows,jain,commits,commit_attach,commit_other,replacements,overflow,gc0,gc1,gc2,owner_coding_pct,owner_done_wait_pct,owner_close_wait_pct,static_owner_coding_pct,static_owner_done_wait_pct,static_owner_close_wait_pct\n");

        /// <summary>The hold breakdown by section kind and result.</summary>
        private readonly StringBuilder _sections = new("variant,repetition,section,result,count,p50_hold_us,p99_hold_us,max_hold_us,total_hold_ms\n");

        /// <summary>Writes a line to the test output and the evidence file.</summary>
        public static void Line(string line) => H264WavefrontSchedulerTests.Report(line);

        /// <summary>Records the owner-alone rate.</summary>
        public void OwnerAlone(double unit, double rowsPerSecond)
        {
            _ownerAlone[unit] = rowsPerSecond;
            Line(string.Create(CultureInfo.InvariantCulture, $"owner alone, {unit} us rows: {rowsPerSecond:F1} rows/s of coding time"));
        }

        /// <summary>Writes a run's raw samples.</summary>
        public void Raw(Variant v, int repetition, RunResult r)
        {
            if (directory is null || r.Probe is null)
            {
                return;
            }

            var p = r.Probe;
            var path = Path.Combine(directory, string.Create(CultureInfo.InvariantCulture, $"raw-{v.Name}-r{repetition}.csv"));
            using var writer = new StreamWriter(path);
            writer.WriteLine("requested_ticks,helper,section,result,hold_ticks,latency_ticks,contended_wait_ticks");
            for (var i = 0; i < p.Count; i++)
            {
                writer.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{p.Requested[i]},{p.Helpers[i]},{(H264WavefrontSection)p.Kinds[i]},{(WavefrontInstructionKind)p.Results[i]},{p.Holds[i]},{p.Latencies[i]},{p.Waits[i]}"));
            }

            using var mail = new StreamWriter(Path.Combine(directory, string.Create(CultureInfo.InvariantCulture, $"raw-{v.Name}-r{repetition}-mail.csv")));
            mail.WriteLine("latency_ticks");
            for (var i = 0; i < p.MailCount; i++)
            {
                mail.WriteLine(p.Mail[i].ToString(CultureInfo.InvariantCulture));
            }
        }

        /// <summary>Summarizes one repetition of a variant against its baseline.</summary>
        public void Result(Variant v, int repetition, RunResult s, RunResult? baseline)
        {
            var p = s.Probe!;
            var f = (double)Stopwatch.Frequency;
            double Us(long ticks) => ticks * 1e6 / f;
            var holds = p.Holds.AsSpan(0, p.Count).ToArray();
            Array.Sort(holds);
            var total = holds.Sum();
            var waits = p.Waits.AsSpan(0, p.Count).ToArray().Where(w => w >= 0).ToArray();
            Array.Sort(waits);
            var decisions = Enumerable.Range(0, p.Count).Where(i => p.Helpers[i] >= 0).Select(i => p.Latencies[i]).ToArray();
            Array.Sort(decisions);
            var mail = p.Mail.AsSpan(0, p.MailCount).ToArray();
            Array.Sort(mail);
            var commits = Enumerable.Range(0, p.Count).Where(i => p.Kinds[i] == (byte)H264WavefrontSection.Commit).ToArray();
            var commitAttach = commits.Count(i => p.Results[i] == (byte)WavefrontInstructionKind.Attach);
            var helperWall = s.Seconds * f * v.Helpers;
            double Activity(H264WavefrontHelperActivity a) => Enumerable.Range(0, v.Helpers).Sum(h => (double)p.ActivityTicks[(h * 4) + (int)a]);
            var helperUnits = Enumerable.Range(0, v.Helpers).Sum(h => p.ActivityCounts[h * 4]);
            var decisionWait = p.DecisionTicks.Sum();
            var ownerRate = s.OwnerCodingTicks == 0 ? 0 : s.OwnerRows * f / s.OwnerCodingTicks;
            var alone = _ownerAlone[v.UnitMicroseconds];
            var throughput = (s.OwnerRows + s.HelperRows) / s.Seconds;
            var staticThroughput = baseline is null ? 0 : (baseline.OwnerRows + baseline.HelperRows) / baseline.Seconds;
            var jain = Jain(s.SeatHelperRows);
            var row = string.Create(CultureInfo.InvariantCulture, $"{v.Name},{repetition},{v.UnitMicroseconds},{v.Slots},{v.Helpers},{v.Sessions},{v.Cap},{s.Seconds:F3},{holds.Length},{holds.Length / s.Seconds:F1},{(helperUnits == 0 ? 0 : (double)holds.Length / helperUnits):F4},{Us(total) / 1e3:F3},{(holds.Length == 0 ? 0 : Us(total) / holds.Length):F3},{Us(Pct(holds, 0.5)):F3},{Us(Pct(holds, 0.95)):F3},{Us(Pct(holds, 0.99)):F3},{Us(Pct(holds, 1)):F3},{total * 100 / (s.Seconds * f):F4},{waits.Length},{Us(Pct(waits, 0.5)):F3},{Us(Pct(waits, 0.99)):F3},{Us(Pct(waits, 1)):F3},{Us(Pct(decisions, 0.5)):F3},{Us(Pct(decisions, 0.99)):F3},{Us(Pct(decisions, 1)):F3},{Activity(H264WavefrontHelperActivity.Unit) * 100 / helperWall:F3},{decisionWait * 100 / helperWall:F4},{(Activity(H264WavefrontHelperActivity.Attach) + Activity(H264WavefrontHelperActivity.Detach)) * 100 / helperWall:F4},{Activity(H264WavefrontHelperActivity.Parked) * 100 / helperWall:F3},{mail.Length},{Us(Pct(mail, 0.5)):F3},{Us(Pct(mail, 0.99)):F3},{Us(Pct(mail, 1)):F3},{ownerRate:F1},{alone:F1},{(alone == 0 ? 0 : ownerRate / alone):F4},{(alone == 0 || baseline is null || baseline.OwnerCodingTicks == 0 ? 0 : baseline.OwnerRows * f / baseline.OwnerCodingTicks / alone):F4},{s.Pictures},{throughput:F1},{staticThroughput:F1},{(staticThroughput == 0 ? 0 : throughput / staticThroughput):F4},{s.HelperRows},{baseline?.HelperRows ?? 0},{jain:F4},{commits.Length},{commitAttach},{commits.Length - commitAttach},{s.Replacements},{p.Overflow},{s.Collections.Gen0},{s.Collections.Gen1},{s.Collections.Gen2},{OwnerPct(v, s, s.OwnerCodingTicks):F3},{OwnerPct(v, s, s.OwnerDoneWaitTicks):F3},{OwnerPct(v, s, s.OwnerCloseWaitTicks):F3},{OwnerPct(v, baseline, baseline?.OwnerCodingTicks ?? 0):F3},{OwnerPct(v, baseline, baseline?.OwnerDoneWaitTicks ?? 0):F3},{OwnerPct(v, baseline, baseline?.OwnerCloseWaitTicks ?? 0):F3}");
            _csv.AppendLine(row);
            Line($"lock {row}");
            foreach (var group in Enumerable.Range(0, p.Count).GroupBy(i => ((H264WavefrontSection)p.Kinds[i], p.Helpers[i] >= 0 ? ((WavefrontInstructionKind)p.Results[i]).ToString() : "owner")).OrderBy(g => g.Key.Item1).ThenBy(g => g.Key.Item2, StringComparer.Ordinal))
            {
                var sorted = group.Select(i => p.Holds[i]).Order().ToArray();
                _sections.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{v.Name},{repetition},{group.Key.Item1},{group.Key.Item2},{sorted.Length},{Us(Pct(sorted, 0.5)):F3},{Us(Pct(sorted, 0.99)):F3},{Us(Pct(sorted, 1)):F3},{Us(sorted.Sum()) / 1e3:F3}"));
            }
            if (s.SchedulerFaults != 0 || s.JobFaults != 0)
            {
                Line(string.Create(CultureInfo.InvariantCulture, $"faults in {v.Name} r{repetition}: scheduler {s.SchedulerFaults}, job {s.JobFaults}"));
            }
        }

        /// <summary>Writes the summary CSV.</summary>
        public void Close()
        {
            if (directory is not null)
            {
                File.WriteAllText(Path.Combine(directory, "lock-occupancy-summary.csv"), _csv.ToString());
                File.WriteAllText(Path.Combine(directory, "lock-holds-by-section.csv"), _sections.ToString());
            }
        }

        /// <summary>Returns owner time as a percentage of the owners' wall time in a run.</summary>
        private static double OwnerPct(Variant v, RunResult? r, long ticks) => r is null || v.Sessions == 0 ? 0 : ticks * 100.0 / (r.Seconds * Stopwatch.Frequency * v.Sessions);

        /// <summary>Returns the nearest-rank percentile of sorted samples.</summary>
        private static long Pct(long[] sorted, double q) => sorted.Length == 0 ? 0 : sorted[Math.Clamp((int)Math.Ceiling(q * sorted.Length) - 1, 0, sorted.Length - 1)];

        /// <summary>Returns Jain's fairness index, or 1 for no samples.</summary>
        private static double Jain(double[] x)
        {
            var sum = x.Sum();
            var squares = x.Sum(v => v * v);
            return squares == 0 ? 1 : sum * sum / (x.Length * squares);
        }
    }
}
