using System.Runtime.CompilerServices;

namespace PerformanceEnhancer.Core.Parallel;

/// <summary>
/// Derives deterministic, collision-resistant per-entity per-tick seeds so
/// parallel worker tasks avoid mutating a shared global RNG state.
/// </summary>
public static class WorkerSeedProvider {
  /// <summary>
  /// Computes a well-mixed 32-bit seed from tick and entity identifier
  /// using splitmix-style integer avalanche steps.
  /// </summary>
  /// <param name="tick">Current simulation tick.</param>
  /// <param name="entityId">Stable unique entity identifier.</param>
  /// <param name="salt">Optional domain separator.</param>
  /// <returns>Deterministic mixed seed for this worker item.</returns>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static int DeriveSeed(int tick, int entityId, int salt = 0) {
    unchecked {
      ulong x = ((ulong)(uint)tick << 32) | (uint)entityId;
      x ^= (uint)salt * 0x9E3779B97F4A7C15UL;
      x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
      x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
      x ^= x >> 31;
      return (int)(x ^ (x >> 32));
    }
  }
}
