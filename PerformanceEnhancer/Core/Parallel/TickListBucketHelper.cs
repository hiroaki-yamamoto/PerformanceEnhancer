namespace PerformanceEnhancer.Core.Parallel;

/// <summary>
/// Pure helper for computing <c>TickList</c> bucket indices matching vanilla
/// RimWorld <c>Normal</c> (1), <c>Rare</c> (250), and <c>Long</c> (2000)
/// bucket distribution while safely handling <see cref="int.MinValue"/>.
/// </summary>
public static class TickListBucketHelper {
  /// <summary>
  /// Computes the bucket index for an item with the given
  /// <paramref name="hashCode"/> across <paramref name="bucketCount"/>
  /// buckets.
  /// </summary>
  /// <param name="hashCode">Item hash code.</param>
  /// <param name="bucketCount">Number of buckets in the tick list.</param>
  /// <returns>Bucket index in <c>[0, bucketCount)</c>.</returns>
  public static int GetItemBucketIndex(int hashCode, int bucketCount) {
    if (bucketCount <= 1) {
      return 0;
    }
    long abs = hashCode >= 0 ? hashCode : -(long)hashCode;
    return (int)(abs % bucketCount);
  }

  /// <summary>
  /// Computes the active bucket index to tick for the given
  /// <paramref name="ticksGame"/>.
  /// </summary>
  /// <param name="ticksGame">Current simulation tick.</param>
  /// <param name="bucketCount">Number of buckets in the tick list.</param>
  /// <returns>Active bucket index in <c>[0, bucketCount)</c>.</returns>
  public static int GetActiveBucketIndex(int ticksGame, int bucketCount) {
    if (bucketCount <= 1) {
      return 0;
    }
    int mod = ticksGame % bucketCount;
    return mod >= 0 ? mod : mod + bucketCount;
  }
}
