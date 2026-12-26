using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace PerformanceEnhancer.Core.Caches;

/// <summary>
/// Thread-safe, target-keyed bucket index backed by immutable entry arrays.
/// Lookups are lock-free and allocation-free; mutations serialize on a single
/// write lock and atomically swap small copy-on-write arrays per bucket.
/// </summary>
/// <typeparam name="TEntry">Entry type stored per target key.</typeparam>
public sealed class ReservationBucketIndex<TEntry> where TEntry : class {
  private readonly ConcurrentDictionary<TargetKey, TEntry[]> _buckets =
    new();
  private readonly Lock _writeLock = new();
  private int _count;

  /// <summary>
  /// Gets the approximate total number of indexed entries across all keys.
  /// </summary>
  public int Count => Volatile.Read(ref _count);

  /// <summary>
  /// Returns an immutable snapshot array of entries indexed under
  /// <paramref name="key"/>, or an empty array if none exist.
  /// </summary>
  /// <param name="key">Normalized target key.</param>
  /// <returns>Immutable array snapshot safe to enumerate lock-free.</returns>
  public TEntry[] GetSnapshot(TargetKey key) {
    if (_buckets.TryGetValue(key, out TEntry[]? bucket)) {
      return bucket;
    }
    return Array.Empty<TEntry>();
  }

  /// <summary>
  /// Adds an entry to the bucket for <paramref name="key"/>. Duplicate
  /// references in the same bucket are ignored.
  /// </summary>
  /// <param name="key">Normalized target key.</param>
  /// <param name="entry">Entry instance to index.</param>
  public void Add(TargetKey key, TEntry entry) {
    if (entry == null) {
      return;
    }
    lock (_writeLock) {
      if (_buckets.TryGetValue(key, out TEntry[]? existing)) {
        for (int i = 0; i < existing.Length; i++) {
          if (ReferenceEquals(existing[i], entry)) {
            return;
          }
        }
        var updated = new TEntry[existing.Length + 1];
        Array.Copy(existing, updated, existing.Length);
        updated[existing.Length] = entry;
        _buckets[key] = updated;
      } else {
        _buckets[key] = new[] { entry };
      }
      Volatile.Write(ref _count, _count + 1);
    }
  }

  /// <summary>
  /// Removes a specific entry reference from the bucket for
  /// <paramref name="key"/>. Empty buckets are removed immediately.
  /// </summary>
  /// <param name="key">Normalized target key.</param>
  /// <param name="entry">Entry instance to remove.</param>
  /// <returns><c>true</c> if the entry was found and removed.</returns>
  public bool Remove(TargetKey key, TEntry entry) {
    if (entry == null) {
      return false;
    }
    lock (_writeLock) {
      if (!_buckets.TryGetValue(key, out TEntry[]? existing)) {
        return false;
      }
      int idx = -1;
      for (int i = 0; i < existing.Length; i++) {
        if (ReferenceEquals(existing[i], entry)) {
          idx = i;
          break;
        }
      }
      if (idx < 0) {
        return false;
      }
      if (existing.Length == 1) {
        _buckets.TryRemove(key, out _);
      } else {
        var updated = new TEntry[existing.Length - 1];
        if (idx > 0) {
          Array.Copy(existing, 0, updated, 0, idx);
        }
        if (idx < existing.Length - 1) {
          Array.Copy(
            existing, idx + 1, updated, idx, existing.Length - idx - 1);
        }
        _buckets[key] = updated;
      }
      Volatile.Write(ref _count, _count - 1);
      return true;
    }
  }

  /// <summary>
  /// Removes all entries indexed under <paramref name="key"/>.
  /// </summary>
  /// <param name="key">Normalized target key.</param>
  /// <returns>Number of entries removed.</returns>
  public int RemoveAllForTarget(TargetKey key) {
    lock (_writeLock) {
      if (_buckets.TryRemove(key, out TEntry[]? removed)) {
        Volatile.Write(ref _count, _count - removed.Length);
        return removed.Length;
      }
      return 0;
    }
  }

  /// <summary>
  /// Removes every entry matching <paramref name="predicate"/> across all
  /// buckets. Used by infrequent claimant-wide releases.
  /// </summary>
  /// <param name="predicate">Predicate returning true to remove.</param>
  /// <returns>Total number of removed entries.</returns>
  public int RemoveWhere(Predicate<TEntry> predicate) {
    if (predicate == null) {
      throw new ArgumentNullException(nameof(predicate));
    }
    lock (_writeLock) {
      int totalRemoved = 0;
      List<TargetKey>? emptyKeys = null;
      foreach (KeyValuePair<TargetKey, TEntry[]> kvp in _buckets) {
        TEntry[] arr = kvp.Value;
        int keepCount = 0;
        for (int i = 0; i < arr.Length; i++) {
          if (!predicate(arr[i])) {
            keepCount++;
          }
        }
        if (keepCount == arr.Length) {
          continue;
        }
        totalRemoved += arr.Length - keepCount;
        if (keepCount == 0) {
          emptyKeys ??= new List<TargetKey>();
          emptyKeys.Add(kvp.Key);
        } else {
          var updated = new TEntry[keepCount];
          int write = 0;
          for (int i = 0; i < arr.Length; i++) {
            if (!predicate(arr[i])) {
              updated[write++] = arr[i];
            }
          }
          _buckets[kvp.Key] = updated;
        }
      }
      if (emptyKeys != null) {
        for (int i = 0; i < emptyKeys.Count; i++) {
          _buckets.TryRemove(emptyKeys[i], out _);
        }
      }
      if (totalRemoved > 0) {
        Volatile.Write(ref _count, _count - totalRemoved);
      }
      return totalRemoved;
    }
  }

  /// <summary>
  /// Clears all buckets and resets the count to zero.
  /// </summary>
  public void Clear() {
    lock (_writeLock) {
      _buckets.Clear();
      Volatile.Write(ref _count, 0);
    }
  }
}
