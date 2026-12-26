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

  /// <summary>Minimum allowed CPU cores for parallel pawn ticks.</summary>
  public const int MinParallelPawnTickCores = 1;

  /// <summary>
  /// Maximum allowed CPU cores for parallel pawn ticks on this machine.
  /// </summary>
  public static int MaxParallelPawnTickCores =>
    Math.Max(MinParallelPawnTickCores, Environment.ProcessorCount);

  /// <summary>
  /// Default CPU core count for parallel pawn ticks (all logical cores).
  /// </summary>
  public static int DefaultParallelPawnTickCores =>
    MaxParallelPawnTickCores;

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

  /// <summary>
  /// Clamps a parallel pawn tick core count into the range supported by the
  /// current machine.
  /// </summary>
  /// <param name="cores">Requested number of CPU cores.</param>
  /// <returns>
  /// Clamped value between <see cref="MinParallelPawnTickCores"/> and
  /// <see cref="MaxParallelPawnTickCores"/> inclusive.
  /// </returns>
  public static int ClampParallelPawnTickCores(int cores) {
    return ClampParallelPawnTickCores(cores, MaxParallelPawnTickCores);
  }

  /// <summary>
  /// Clamps a parallel pawn tick core count into the range
  /// [<see cref="MinParallelPawnTickCores"/>, <paramref name="maxCores"/>].
  /// Values of <paramref name="maxCores"/> below the minimum are raised to
  /// <see cref="MinParallelPawnTickCores"/>.
  /// </summary>
  /// <param name="cores">Requested number of CPU cores.</param>
  /// <param name="maxCores">
  /// Upper bound on available logical CPU cores.
  /// </param>
  /// <returns>Clamped CPU core count.</returns>
  public static int ClampParallelPawnTickCores(int cores, int maxCores) {
    int upper = Math.Max(MinParallelPawnTickCores, maxCores);
    return Math.Clamp(cores, MinParallelPawnTickCores, upper);
  }
}
