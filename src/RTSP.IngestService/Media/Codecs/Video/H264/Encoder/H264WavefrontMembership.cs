// One encoder's membership of the process-wide wavefront scheduler (Phase 8 Stage 3 design, revision 3, §5.4, §5.5,
// §11.5–§11.6), driven by the encoder's own thread. It is the owner side of the protocol and the only path by which an
// encoder reaches the scheduler, so it enforces the order: register as an owner once, for the encoder's lifetime; for
// each eligible configuration register a slot and bind the job to that slot incarnation; publish and unpublish one
// picture at a time with the job's increasing generation; release the slot (unbinding the job first) between
// pictures; leave in reverse: unpublish, release the slot, deregister the owner. A step out of order is refused
// without effect, and nothing reaches the scheduler once the owner has deregistered. When the scheduler is stopping or
// its registry is full, the membership simply has no slot and every picture is coded by its owner alone. Disposal
// asked for while the job is inside a picture is completed when the picture ends, after it has been unpublished.
// Not thread-safe, like the encoder that owns it.

namespace RTSP.IngestService.Media.Codecs.Video.H264.Encoder;

/// <summary>Where an encoder stands in its scheduler membership.</summary>
internal enum H264WavefrontMembershipState : byte
{
    /// <summary>Not an owner: never registered (the scheduler was stopping) or deregistered.</summary>
    Ended,

    /// <summary>A registered owner without a slot; pictures are coded by the owner alone.</summary>
    Owner,

    /// <summary>A registered owner with a slot and no published picture.</summary>
    Slot,

    /// <summary>A registered owner with a published picture.</summary>
    Published,
}

/// <summary>An encoder's ordered membership of an <see cref="H264WavefrontScheduler"/>.</summary>
internal sealed class H264WavefrontMembership : IDisposable
{
    /// <summary>The scheduler.</summary>
    private readonly H264WavefrontScheduler _scheduler;

    /// <summary>The job bound to the slot, or null without a slot.</summary>
    private H264WavefrontJob? _job;

    /// <summary>The generation last published on the current slot, or 0.</summary>
    private long _generation;

    /// <summary>Whether <see cref="Dispose"/> was asked for inside a picture and waits for <see cref="EndPicture"/>.</summary>
    private bool _disposeDeferred;

    /// <summary>Initializes a new instance of the <see cref="H264WavefrontMembership"/> class: registers the owner.</summary>
    /// <param name="scheduler">The scheduler.</param>
    public H264WavefrontMembership(H264WavefrontScheduler scheduler)
    {
        ArgumentNullException.ThrowIfNull(scheduler);
        _scheduler = scheduler;
        if (!scheduler.RegisterOwner())
        {
            Outcome = WavefrontRegistrationOutcome.Stopping;
            return;
        }

        State = H264WavefrontMembershipState.Owner;
    }

    /// <summary>Initializes a new instance of the <see cref="H264WavefrontMembership"/> class: registers the owner, then a slot for the job.</summary>
    /// <param name="scheduler">The scheduler.</param>
    /// <param name="job">The encoder's job, between pictures.</param>
    /// <param name="cap">The most helpers the slot may hold.</param>
    public H264WavefrontMembership(H264WavefrontScheduler scheduler, H264WavefrontJob job, int cap)
        : this(scheduler)
    {
        try
        {
            _ = TryRegisterSlot(job, cap);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Gets the membership state.</summary>
    public H264WavefrontMembershipState State { get; private set; }

    /// <summary>Gets the outcome of the latest slot registration (<see cref="WavefrontRegistrationOutcome.Stopping"/> also when the owner could not register).</summary>
    public WavefrontRegistrationOutcome Outcome { get; private set; }

    /// <summary>Gets the slot, or -1 without one.</summary>
    public int Slot { get; private set; } = -1;

    /// <summary>Gets the slot incarnation version, or 0 without a slot.</summary>
    public int Version { get; private set; }

    /// <summary>Gets whether a disposal waits for the current picture to end.</summary>
    public bool DisposeDeferred => _disposeDeferred;

    /// <summary>Registers a slot for a job and binds the job to it; refused unless this is a registered owner without a slot.</summary>
    /// <param name="job">The job, between pictures.</param>
    /// <param name="cap">The most helpers the slot may hold.</param>
    /// <returns>Whether a slot was registered; otherwise <see cref="Outcome"/> says why, or the state refused it.</returns>
    public bool TryRegisterSlot(H264WavefrontJob job, int cap)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cap);
        if (!job.IsBetweenPictures)
        {
            throw new InvalidOperationException("The wavefront job is in a picture.");
        }

        if (State != H264WavefrontMembershipState.Owner)
        {
            return false;
        }

        var registration = _scheduler.RegisterSlot(job, cap);
        Outcome = registration.Outcome;
        if (registration.Outcome != WavefrontRegistrationOutcome.Registered)
        {
            return false;
        }

        job.Bind(registration.Version);
        _job = job;
        _generation = 0;
        Slot = registration.Slot;
        Version = registration.Version;
        State = H264WavefrontMembershipState.Slot;
        return true;
    }

    /// <summary>Publishes the job's opened picture, lock-free.</summary>
    /// <param name="generation">The job's current generation.</param>
    /// <returns>Whether the picture was published; otherwise its owner codes it alone.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The generation does not increase.</exception>
    public bool Publish(long generation)
    {
        if (State != H264WavefrontMembershipState.Slot || _disposeDeferred || generation > H264WavefrontScheduler.MaxGeneration)
        {
            return false;
        }

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(generation, _generation);
        _scheduler.Publish(Slot, Version, generation);
        _generation = generation;
        State = H264WavefrontMembershipState.Published;
        return true;
    }

    /// <summary>Withdraws the published picture, lock-free; does nothing if none is published.</summary>
    public void Unpublish()
    {
        if (State != H264WavefrontMembershipState.Published)
        {
            return;
        }

        _scheduler.Unpublish(Slot, Version, _generation);
        State = H264WavefrontMembershipState.Slot;
    }

    /// <summary>Releases the slot between pictures; refused while a picture is published or the job is in a picture.</summary>
    /// <returns>Whether a slot was released.</returns>
    public bool ReleaseSlot()
    {
        if (State != H264WavefrontMembershipState.Slot || !_job!.IsBetweenPictures)
        {
            return false;
        }

        _job.Unbind();
        _ = _scheduler.DeregisterSlot(Slot, Version);
        _job = null;
        Slot = -1;
        Version = 0;
        State = H264WavefrontMembershipState.Owner;
        return true;
    }

    /// <summary>Deregisters the owner; refused while it holds a slot.</summary>
    /// <returns>Whether the owner was deregistered.</returns>
    public bool DeregisterOwner()
    {
        if (State != H264WavefrontMembershipState.Owner)
        {
            return false;
        }

        _ = _scheduler.DeregisterOwner();
        State = H264WavefrontMembershipState.Ended;
        return true;
    }

    /// <summary>Called by the encoding thread after each picture has been closed and unpublished: completes a deferred disposal.</summary>
    public void EndPicture()
    {
        if (_disposeDeferred)
        {
            _disposeDeferred = false;
            Dispose();
        }
    }

    /// <summary>Leaves in order: unpublishes, releases the slot, deregisters the owner; inside a picture, waits for <see cref="EndPicture"/>. Repeated calls do nothing.</summary>
    public void Dispose()
    {
        if (_job is { IsBetweenPictures: false })
        {
            _disposeDeferred = true;
            return;
        }

        Unpublish();
        _ = ReleaseSlot();
        _ = DeregisterOwner();
    }
}
