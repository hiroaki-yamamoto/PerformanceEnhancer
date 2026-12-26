namespace PerformanceEnhancer.Core.Collections;

/// <summary>
/// Allocation-free collection helpers avoiding LINQ wrappers and boxing
/// while preserving deterministic weighted-selection call order.
/// </summary>
public static class ZeroAllocHelpers {
  /// <summary>
  /// Selects an element from <paramref name="items"/> weighted by
  /// <paramref name="weightSelector"/> using an indexed loop and a single
  /// sample from <paramref name="nextUnitSample"/> (expected in [0, 1)).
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

    float totalWeight = 0f;
    int lastPositiveIndex = -1;
    int positiveCount = 0;
    int count = items.Count;
    for (int i = 0; i < count; i++) {
      float w = weightSelector(items[i]);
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
      T candidate = items[i];
      float w = weightSelector(candidate);
      if (w <= 0f) {
        continue;
      }
      accum += w;
      if (accum >= target) {
        result = candidate;
        return true;
      }
    }

    result = items[lastPositiveIndex];
    return true;
  }
}
