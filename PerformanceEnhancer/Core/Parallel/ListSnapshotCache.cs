using System.Collections.Concurrent;

namespace PerformanceEnhancer.Core.Parallel;

/// <summary>
/// Thread-safe cache of immutable <see cref="List{T}"/> snapshots keyed by
/// source list identity. Readers share cached copies with zero per-call
/// allocation under a read lock, and writers invalidate cached entries under
/// the corresponding write lock without mutating previously published copies.
/// </summary>
/// <typeparam name="T">Element type stored in the lists.</typeparam>
public sealed class ListSnapshotCache<T> {
  private static readonly List<T> EmptySnapshot = new(0);

  private readonly ConcurrentDictionary<List<T>, List<T>> _snapshots =
    new(ReferenceEqualityComparer.Instance);
  private int _populated;

  /// <summary>
  /// Returns a shared empty list when <paramref name="source"/> is empty, or
  /// an immutable cached copy of <paramref name="source"/> created lazily on
  /// first read after the most recent invalidation.
  /// </summary>
  /// <param name="source">
  /// Live backing list inspected while the caller holds the read lock.
  /// </param>
  /// <returns>
  /// A read-only snapshot safe to iterate after releasing the lock.
  /// </returns>
  public List<T> GetOrCreate(List<T> source) {
    ArgumentNullException.ThrowIfNull(source);
    if (source.Count == 0) {
      return EmptySnapshot;
    }
    if (_snapshots.TryGetValue(source, out List<T>? cached)) {
      return cached;
    }
    var copy = new List<T>(source);
    Volatile.Write(ref _populated, 1);
    List<T> result = _snapshots.GetOrAdd(source, copy);
    Volatile.Write(ref _populated, 1);
    return result;
  }

  /// <summary>
  /// Evicts all cached snapshots so subsequent readers capture updated
  /// contents. Previously returned snapshot lists remain intact for any
  /// in-flight readers.
  /// </summary>
  public void Invalidate() {
    if (Volatile.Read(ref _populated) == 0) {
      return;
    }
    Volatile.Write(ref _populated, 0);
    _snapshots.Clear();
  }
}
