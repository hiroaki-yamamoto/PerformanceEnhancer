namespace PerformanceEnhancer.Core.Parallel;

/// <summary>
/// Lock-free scheduler that spreads RimWorld's four periodic alert scans
/// (quests, precepts, scenario parts, and delayed signal actions) across
/// distinct frames or throttled update cycles so they never spike together.
/// </summary>
public sealed class StaggeredAlertScheduler {
  /// <summary>
  /// Number of periodic dynamic alert categories in vanilla.
  /// </summary>
  public const int CategoryCount = 4;

  /// <summary>Vanilla frame period used by periodic alert scans.</summary>
  public const int VanillaPeriodFrames = 20;

  private const long CategoryMask = CategoryCount - 1;

  private long _cycleCounter = -1;

  /// <summary>
  /// Advances the round-robin category selector for a newly allowed
  /// throttled alert update window. Wait-free.
  /// </summary>
  /// <returns>
  /// Category index in <c>[0, CategoryCount)</c> selected for this window.
  /// </returns>
  public int AdvanceCycle() {
    long next = Interlocked.Increment(ref _cycleCounter);
    return (int)(next & CategoryMask);
  }

  /// <summary>
  /// Gets the category index selected for the most recent throttled window,
  /// or <c>-1</c> if no cycle has started yet.
  /// </summary>
  public int ActiveCategory {
    get {
      long counter = Volatile.Read(ref _cycleCounter);
      return counter < 0 ? -1 : (int)(counter & CategoryMask);
    }
  }

  /// <summary>
  /// Determines whether <paramref name="categoryIndex"/> should run during
  /// the current <c>AlertsReadout</c> update.
  /// </summary>
  /// <param name="categoryIndex">
  /// Periodic category index (<c>0</c>=quests, <c>1</c>=precepts,
  /// <c>2</c>=scenario, <c>3</c>=delayed actions).
  /// </param>
  /// <param name="intervalTicks">
  /// Configured alert throttling interval in ticks.
  /// </param>
  /// <param name="frameCount">Current Unity/engine frame counter.</param>
  /// <returns><c>true</c> if the category scan should execute now.</returns>
  public bool ShouldRunCategory(
    int categoryIndex,
    int intervalTicks,
    int frameCount) {
    if ((uint)categoryIndex >= CategoryCount) {
      return false;
    }

    if (intervalTicks <= 1) {
      // Spread vanilla's 20-frame burst evenly onto frames 0, 5, 10, 15.
      int slot = categoryIndex * (VanillaPeriodFrames / CategoryCount);
      int mod = (int)((uint)frameCount % VanillaPeriodFrames);
      return mod == slot;
    }

    return ActiveCategory == categoryIndex;
  }

  /// <summary>Resets scheduler state on world or map reset.</summary>
  public void Reset() {
    Volatile.Write(ref _cycleCounter, -1);
  }
}
