// Phase 8 Stage 3d stand-in for the helper-memory budget (design revision 3, §10.6; implemented in stage 3f): every
// reservation succeeds and nothing is counted. It exists only so that H264Encoder.Configure already follows the stage
// 3f order (reserve before registering a slot and building the helper contexts; release on Reconfigure and Dispose).
// It bounds nothing and no memory-safety claim rests on it. Stage 3f replaces it with H264HelperMemoryBudget.

namespace RTSP.IngestService.Media.Codecs.Video.H264.Encoder;

/// <summary>The always-succeeding helper-memory reservation of stage 3d.</summary>
internal static class H264HelperMemoryReservationStub
{
    /// <summary>Adjusts an encoder's reservation; the stub always succeeds and records nothing.</summary>
    /// <param name="reserved">The bytes the encoder holds now.</param>
    /// <param name="needed">The bytes it needs.</param>
    /// <returns>Always true.</returns>
    public static bool TryAdjust(long reserved, long needed)
    {
        _ = reserved;
        _ = needed;
        return true;
    }

    /// <summary>Releases an encoder's reservation; the stub records nothing.</summary>
    /// <param name="reserved">The bytes the encoder holds.</param>
    public static void Release(long reserved) => _ = reserved;
}
