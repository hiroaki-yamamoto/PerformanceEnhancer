using System;

namespace PerformanceEnhancer.Core.Settings;

/// <summary>
/// Central default values and validation bounds for all optimization
/// settings defined in the technical specification.
/// </summary>
public static class SettingsDefaults {
  /// <summary>Default alert update interval in simulation ticks.</summary>
  public const int DefaultAlertUpdateIntervalTicks = 30;

  /// <summary>Minimum allowed alert update interval in ticks.</summary>
  public const int MinAlertUpdateIntervalTicks = 1;

  /// <summary>Maximum allowed alert update interval in ticks.</summary>
  public const int MaxAlertUpdateIntervalTicks = 240;

  /// <summary>Safety TTL in ticks for per-cell beauty cache entries.</summary>
  public const int BeautyCacheMaxAgeTicks = 1024;

  /// <summary>Safety TTL in ticks for haul negative cache entries.</summary>
  public const int HaulNegativeCacheMaxAgeTicks = 600;

  /// <summary>Safety TTL in ticks for stat and comfort temp caches.</summary>
  public const int StatCacheMaxAgeTicks = 600;

  /// <summary>Default capacity for ColoredText LRU cache.</summary>
  public const int ColoredTextCacheCapacity = 2048;

  /// <summary>
  /// Clamps an alert update interval into the supported range.
  /// </summary>
  /// <param name="ticks">Requested interval in ticks.</param>
  /// <returns>Clamped value between 1 and 240 inclusive.</returns>
  public static int ClampAlertInterval(int ticks) {
    return Math.Clamp(
      ticks, MinAlertUpdateIntervalTicks, MaxAlertUpdateIntervalTicks);
  }
}
