// The internal parallelism parameter of H264Encoder (Phase 8 Stage 3 design, revision 3, §6.2, §12): the process-wide
// wavefront scheduler an encoder borrows helpers from, the most helpers its slot may hold, and the smallest picture
// coded in parallel. The caller owns the scheduler; an encoder never creates, starts or disposes it. Nothing in the
// service constructs this parameter yet: no configuration or dependency injection reaches it, so production encoders
// stay serial.

namespace RTSP.IngestService.Media.Codecs.Video.H264.Encoder;

/// <summary>Selects scheduler-served row-wavefront coding for an <see cref="H264Encoder"/>.</summary>
internal sealed class H264EncoderParallelism
{
    /// <summary>The default smallest parallel picture: 1280x720 (design §13.2; not lowered without 480p/576p measurements).</summary>
    public const int DefaultMinParallelMacroblocks = 3600;

    /// <summary>The largest per-session helper cap (design §13.2).</summary>
    public const int MaxHelpersPerSession = 15;

    /// <summary>Initializes a new instance of the <see cref="H264EncoderParallelism"/> class.</summary>
    /// <param name="scheduler">The scheduler; the caller owns and disposes it.</param>
    /// <param name="cap">The most helpers the encoder's slot may hold, 1 to <see cref="MaxHelpersPerSession"/>; also its helper contexts.</param>
    /// <param name="minParallelMacroblocks">The smallest picture, in macroblocks, coded in parallel; 1 to <see cref="H264EncoderOptions.MaxMacroblocks"/>.</param>
    public H264EncoderParallelism(H264WavefrontScheduler scheduler, int cap, int minParallelMacroblocks = DefaultMinParallelMacroblocks)
    {
        ArgumentNullException.ThrowIfNull(scheduler);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cap);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(cap, MaxHelpersPerSession);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minParallelMacroblocks);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(minParallelMacroblocks, H264EncoderOptions.MaxMacroblocks);
        Scheduler = scheduler;
        Cap = cap;
        MinParallelMacroblocks = minParallelMacroblocks;
    }

    /// <summary>Gets the scheduler.</summary>
    public H264WavefrontScheduler Scheduler { get; }

    /// <summary>Gets the per-session helper cap.</summary>
    public int Cap { get; }

    /// <summary>Gets the smallest picture, in macroblocks, coded in parallel.</summary>
    public int MinParallelMacroblocks { get; }

    /// <summary>Returns whether a layout is coded in parallel (design §6.2, condition 1; the cap is at least 1 by construction).</summary>
    /// <param name="layout">The sequence layout.</param>
    /// <returns>Whether its macroblock count reaches <see cref="MinParallelMacroblocks"/>.</returns>
    public bool IsEligible(H264SequenceLayout layout) => layout.Macroblocks >= MinParallelMacroblocks;

    /// <summary>Returns the helper-owned bytes of a parallel layout (design §10.1): <c>ByteCount(layout, max, C) − ByteCount(layout, max, 0)</c>.</summary>
    /// <param name="layout">The sequence layout.</param>
    /// <param name="maxPayloadBytes">The access-unit RBSP bound.</param>
    /// <param name="cap">The helper contexts.</param>
    /// <returns>The bytes.</returns>
    public static long HelperBytes(H264SequenceLayout layout, int maxPayloadBytes, int cap) =>
        H264PictureEncoder.ByteCount(layout, maxPayloadBytes, cap) - H264PictureEncoder.ByteCount(layout, maxPayloadBytes, 0);
}
