using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace PerformanceEnhancer.Core.Diagnostics;

/// <summary>
/// Lightweight lock-free hit/miss counters for optimization modules.
/// Disabled by default so production hot paths only check a volatile flag.
/// </summary>
public static class ModuleDiagnostics {
  /// <summary>
  /// Immutable snapshot of hit/miss metrics for a single module.
  /// </summary>
  /// <param name="ModuleId">Module identifier.</param>
  /// <param name="Hits">Observed cache hit count.</param>
  /// <param name="Misses">Observed cache miss count.</param>
  public readonly record struct ModuleSnapshot(
    string ModuleId,
    long Hits,
    long Misses);

  private sealed class CounterPair {
    public long Hits;
    public long Misses;
  }

  private static int _enabled;
  private static readonly ConcurrentDictionary<string, CounterPair> _counters =
    new(StringComparer.Ordinal);

  /// <summary>
  /// Gets or sets whether hit/miss recording is active.
  /// </summary>
  public static bool Enabled {
    get => Volatile.Read(ref _enabled) != 0;
    set => Volatile.Write(ref _enabled, value ? 1 : 0);
  }

  /// <summary>
  /// Records a cache hit for <paramref name="moduleId"/> if diagnostics are
  /// enabled.
  /// </summary>
  /// <param name="moduleId">Module identifier.</param>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static void RecordHit(string moduleId) {
    if (Volatile.Read(ref _enabled) != 0) {
      RecordHitSlow(moduleId);
    }
  }

  /// <summary>
  /// Records a cache miss for <paramref name="moduleId"/> if diagnostics are
  /// enabled.
  /// </summary>
  /// <param name="moduleId">Module identifier.</param>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static void RecordMiss(string moduleId) {
    if (Volatile.Read(ref _enabled) != 0) {
      RecordMissSlow(moduleId);
    }
  }

  [MethodImpl(MethodImplOptions.NoInlining)]
  private static void RecordHitSlow(string moduleId) {
    CounterPair pair = _counters.GetOrAdd(moduleId, static _ => new());
    Interlocked.Increment(ref pair.Hits);
  }

  [MethodImpl(MethodImplOptions.NoInlining)]
  private static void RecordMissSlow(string moduleId) {
    CounterPair pair = _counters.GetOrAdd(moduleId, static _ => new());
    Interlocked.Increment(ref pair.Misses);
  }

  /// <summary>
  /// Captures a point-in-time snapshot of all recorded module counters.
  /// </summary>
  /// <returns>Array of snapshots covering every active counter.</returns>
  public static ModuleSnapshot[] Snapshot() {
    var result = new List<ModuleSnapshot>(32);
    foreach (KeyValuePair<string, CounterPair> kvp in _counters) {
      result.Add(new ModuleSnapshot(
        kvp.Key,
        Volatile.Read(ref kvp.Value.Hits),
        Volatile.Read(ref kvp.Value.Misses)));
    }
    return result.Count == 0
      ? Array.Empty<ModuleSnapshot>()
      : result.ToArray();
  }

  /// <summary>
  /// Resets all hit and miss counters to zero.
  /// </summary>
  public static void Reset() {
    _counters.Clear();
  }
}
