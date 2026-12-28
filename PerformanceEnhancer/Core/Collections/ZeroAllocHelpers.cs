using System.Buffers;

namespace PerformanceEnhancer.Core.Collections;

/// <summary>
/// Allocation-free collection helpers avoiding LINQ wrappers and boxing
/// while preserving deterministic weighted-selection call order.
/// </summary>
public static class ZeroAllocHelpers {
  private const int StackWeightLimit = 64;

  /// <summary>
  /// Selects an element from <paramref name="items"/> weighted by
  /// <paramref name="weightSelector"/> using a single-pass indexed weight
  /// evaluation and a single sample from <paramref name="nextUnitSample"/>
  /// (expected in [0, 1)).
  /// </summary>
  /// <typeparam name="T">Element type.</typeparam>
  /// <param name="items">Source list.</param>
  /// <param name="weightSelector">Non-negative weight selector.</param>
  /// <param name="nextUnitSample">RNG callback returning [0, 1).</param>
  /// <param name="result">Selected item when returning true.</param>
  /// <returns><c>true</c> if a positive-weight item was selected.</returns>
  public static bool TryRandomByWeight<T>(
    IReadOnlyList<T> items,
    Func<T, float> weightSelector,
    Func<float> nextUnitSample,
    out T result) {
    ArgumentNullException.ThrowIfNull(weightSelector);
    ArgumentNullException.ThrowIfNull(nextUnitSample);
    if (items == null || items.Count == 0) {
      result = default!;
      return false;
    }

    int count = items.Count;
    float[]? rented = count > StackWeightLimit
      ? ArrayPool<float>.Shared.Rent(count)
      : null;
    try {
      Span<float> weights = rented != null
        ? rented.AsSpan(0, count)
        : stackalloc float[StackWeightLimit];

      float totalWeight = 0f;
      int lastPositiveIndex = -1;
      int positiveCount = 0;
      for (int i = 0; i < count; i++) {
        float w = weightSelector(items[i]);
        weights[i] = w;
        if (w > 0f) {
          totalWeight += w;
          lastPositiveIndex = i;
          positiveCount++;
        }
      }

      if (totalWeight <= 0f || lastPositiveIndex < 0) {
        result = default!;
        return false;
      }

      // Always invoke nextUnitSample exactly once for RNG stream parity.
      float target = nextUnitSample() * totalWeight;
      if (positiveCount == 1) {
        result = items[lastPositiveIndex];
        return true;
      }

      float accum = 0f;
      for (int i = 0; i <= lastPositiveIndex; i++) {
        float w = weights[i];
        if (w <= 0f) {
          continue;
        }
        accum += w;
        if (accum >= target) {
          result = items[i];
          return true;
        }
      }

      result = items[lastPositiveIndex];
      return true;
    } finally {
      if (rented != null) {
        ArrayPool<float>.Shared.Return(rented);
      }
    }
  }
}
