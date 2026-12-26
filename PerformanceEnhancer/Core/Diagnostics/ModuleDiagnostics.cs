using System.Collections.Concurrent;
using System.Threading;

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
    new();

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
  public static void RecordHit(string moduleId) {
    if (Volatile.Read(ref _enabled) == 0) {
      return;
    }
    CounterPair pair = _counters.GetOrAdd(moduleId, static _ => new());
    Interlocked.Increment(ref pair.Hits);
  }

  /// <summary>
  /// Records a cache miss for <paramref name="moduleId"/> if diagnostics are
  /// enabled.
  /// </summary>
  /// <param name="moduleId">Module identifier.</param>
  public static void RecordMiss(string moduleId) {
    if (Volatile.Read(ref _enabled) == 0) {
      return;
    }
    CounterPair pair = _counters.GetOrAdd(moduleId, static _ => new());
    Interlocked.Increment(ref pair.Misses);
  }

  /// <summary>
  /// Captures a point-in-time snapshot of all recorded module counters.
  /// </summary>
  /// <returns>Array of snapshots sorted by insertion enumeration.</returns>
  public static ModuleSnapshot[] Snapshot() {
    var result = new ModuleSnapshot[_counters.Count];
    int idx = 0;
    foreach (var kvp in _counters) {
      if (idx >= result.Length) {
        break;
      }
      result[idx++] = new ModuleSnapshot(
        kvp.Key,
        Volatile.Read(ref kvp.Value.Hits),
        Volatile.Read(ref kvp.Value.Misses));
    }
    return idx == result.Length ? result : result[..idx];
  }

  /// <summary>
  /// Resets all hit and miss counters to zero.
  /// </summary>
  public static void Reset() {
    _counters.Clear();
  }
}
