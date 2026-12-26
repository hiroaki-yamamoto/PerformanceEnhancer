using System.Runtime.CompilerServices;

namespace PerformanceEnhancer.Core.Lifecycle;

/// <summary>
/// Thread-safe monotonic version counter used for lock-free cache
/// invalidation checks across maps, factions, and global state.
/// </summary>
public sealed class GenerationCounter {
  private long _value = 1;

  /// <summary>
  /// Gets the current generation stamp using acquire semantics.
  /// </summary>
  public long Current {
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    get => Volatile.Read(ref _value);
  }

  /// <summary>
  /// Atomically increments the generation stamp and returns the new value.
  /// </summary>
  /// <returns>The incremented generation stamp.</returns>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public long Advance() {
    return Interlocked.Increment(ref _value);
  }

  /// <summary>
  /// Resets the counter to a fresh non-zero baseline greater than zero.
  /// </summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public void Reset() {
    Interlocked.Increment(ref _value);
  }
}
