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
    List<T> result = _snapshots.GetOrAdd(source, copy);
    if (Volatile.Read(ref _populated) == 0) {
      Volatile.Write(ref _populated, 1);
    }
    return result;
  }

  /// <summary>
  /// Returns a shared empty list when <paramref name="source"/> is empty or
  /// contains only <c>null</c> entries, or an immutable cached copy with
  /// <c>null</c> entries stripped without mutating <paramref name="source"/>.
  /// </summary>
  /// <param name="source">
  /// Live backing list inspected while the caller holds the read lock.
  /// </param>
  /// <returns>
  /// A read-only snapshot safe to iterate after releasing the lock.
  /// </returns>
  public List<T> GetOrCreateNonNull(List<T> source) {
    ArgumentNullException.ThrowIfNull(source);
    int count = source.Count;
    if (count == 0) {
      return EmptySnapshot;
    }
    if (_snapshots.TryGetValue(source, out List<T>? cached)) {
      return cached;
    }

    int firstNull = -1;
    for (int i = 0; i < count; i++) {
      if (source[i] is null) {
        firstNull = i;
        break;
      }
    }

    List<T> copy;
    if (firstNull < 0) {
      copy = new List<T>(source);
    } else {
      copy = new List<T>(count - 1);
      for (int i = 0; i < firstNull; i++) {
        copy.Add(source[i]);
      }
      for (int i = firstNull + 1; i < count; i++) {
        T item = source[i];
        if (item is not null) {
          copy.Add(item);
        }
      }
      if (copy.Count == 0) {
        copy = EmptySnapshot;
      }
    }

    List<T> result = _snapshots.GetOrAdd(source, copy);
    if (Volatile.Read(ref _populated) == 0) {
      Volatile.Write(ref _populated, 1);
    }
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
