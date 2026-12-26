using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using PerformanceEnhancer.Core.Pools;

namespace PerformanceEnhancer.Core.Caches;

/// <summary>
/// Thread-safe, target-keyed bucket index backed by immutable entry arrays.
/// Lookups are lock-free and allocation-free; mutations serialize on a single
/// write lock and atomically swap small copy-on-write arrays per bucket (or
/// swap the full bucket map atomically during rebuilds).
/// </summary>
/// <typeparam name="TEntry">Entry type stored per target key.</typeparam>
public sealed class ReservationBucketIndex<TEntry> where TEntry : class {
  private struct GroupBuilder {
    public TEntry First;
    public List<TEntry>? Extra;
  }

  private ConcurrentDictionary<TargetKey, TEntry[]> _buckets = new(1, 16);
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
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public TEntry[] GetSnapshot(TargetKey key) {
    ConcurrentDictionary<TargetKey, TEntry[]> buckets =
      Volatile.Read(ref _buckets);
    if (buckets.TryGetValue(key, out TEntry[]? bucket)) {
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
      ConcurrentDictionary<TargetKey, TEntry[]> buckets = _buckets;
      if (buckets.TryGetValue(key, out TEntry[]? existing)) {
        for (int i = 0; i < existing.Length; i++) {
          if (ReferenceEquals(existing[i], entry)) {
            return;
          }
        }
        var updated = new TEntry[existing.Length + 1];
        Array.Copy(existing, updated, existing.Length);
        updated[existing.Length] = entry;
        buckets[key] = updated;
      } else {
        buckets[key] = new[] { entry };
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
      ConcurrentDictionary<TargetKey, TEntry[]> buckets = _buckets;
      if (!buckets.TryGetValue(key, out TEntry[]? existing)) {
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
        buckets.TryRemove(key, out _);
      } else {
        var updated = new TEntry[existing.Length - 1];
        if (idx > 0) {
          Array.Copy(existing, 0, updated, 0, idx);
        }
        if (idx < existing.Length - 1) {
          Array.Copy(
            existing, idx + 1, updated, idx, existing.Length - idx - 1);
        }
        buckets[key] = updated;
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
    ArgumentNullException.ThrowIfNull(predicate);
    lock (_writeLock) {
      ConcurrentDictionary<TargetKey, TEntry[]> buckets = _buckets;
      int totalRemoved = 0;
      List<TargetKey> emptyKeys = ThreadStaticLists<TargetKey>.Rent();
      try {
        foreach (KeyValuePair<TargetKey, TEntry[]> kvp in buckets) {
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
            emptyKeys.Add(kvp.Key);
          } else {
            var updated = new TEntry[keepCount];
            int write = 0;
            for (int i = 0; i < arr.Length; i++) {
              if (!predicate(arr[i])) {
                updated[write++] = arr[i];
              }
            }
            buckets[kvp.Key] = updated;
          }
        }
        for (int i = 0; i < emptyKeys.Count; i++) {
          buckets.TryRemove(emptyKeys[i], out _);
        }
      } finally {
        ThreadStaticLists<TargetKey>.Return(emptyKeys);
      }
      if (totalRemoved > 0) {
        Volatile.Write(ref _count, _count - totalRemoved);
      }
      return totalRemoved;
    }
  }

  /// <summary>
  /// Atomically replaces all indexed entries from <paramref name="entries"/>
  /// in O(N) time without exposing an empty or partially populated index to
  /// concurrent lock-free readers. Avoids intermediate list allocations for
  /// single-entry buckets.
  /// </summary>
  /// <param name="entries">Authoritative sequence of entries to index.</param>
  /// <param name="keySelector">Extracts the target key for each entry.</param>
  /// <returns>Total number of distinct entries indexed.</returns>
  public int Rebuild(
    IReadOnlyList<TEntry> entries,
    Func<TEntry, TargetKey> keySelector) {
    ArgumentNullException.ThrowIfNull(entries);
    ArgumentNullException.ThrowIfNull(keySelector);
    lock (_writeLock) {
      int count = entries.Count;
      if (count == 0) {
        if (_count != 0 || !_buckets.IsEmpty) {
          Volatile.Write(
            ref _buckets,
            new ConcurrentDictionary<TargetKey, TEntry[]>(1, 16));
          Volatile.Write(ref _count, 0);
        }
        return 0;
      }

      var grouped = new Dictionary<TargetKey, GroupBuilder>(count);
      int total = 0;
      for (int i = 0; i < count; i++) {
        TEntry entry = entries[i];
        if (entry == null) {
          continue;
        }
        TargetKey key = keySelector(entry);
        ref GroupBuilder group =
          ref CollectionsMarshal.GetValueRefOrAddDefault(
            grouped, key, out bool exists);
        if (!exists) {
          group.First = entry;
          total++;
        } else if (!ReferenceEquals(group.First, entry)) {
          if (group.Extra == null) {
            group.Extra = new List<TEntry>(2) { entry };
            total++;
          } else if (!ContainsReference(group.Extra, entry)) {
            group.Extra.Add(entry);
            total++;
          }
        }
      }

      var next = new ConcurrentDictionary<TargetKey, TEntry[]>(
        concurrencyLevel: 1, capacity: grouped.Count);
      foreach (KeyValuePair<TargetKey, GroupBuilder> kvp in grouped) {
        GroupBuilder group = kvp.Value;
        if (group.Extra == null) {
          next[kvp.Key] = new[] { group.First };
        } else {
          int extraCount = group.Extra.Count;
          var arr = new TEntry[extraCount + 1];
          arr[0] = group.First;
          group.Extra.CopyTo(arr, 1);
          next[kvp.Key] = arr;
        }
      }

      Volatile.Write(ref _buckets, next);
      Volatile.Write(ref _count, total);
      return total;
    }
  }

  /// <summary>
  /// Clears all buckets and resets the count to zero.
  /// </summary>
  public void Clear() {
    lock (_writeLock) {
      if (_count == 0 && _buckets.IsEmpty) {
        return;
      }
      Volatile.Write(
        ref _buckets, new ConcurrentDictionary<TargetKey, TEntry[]>(1, 16));
      Volatile.Write(ref _count, 0);
    }
  }

  private static bool ContainsReference(List<TEntry> list, TEntry entry) {
    for (int i = 0; i < list.Count; i++) {
      if (ReferenceEquals(list[i], entry)) {
        return true;
      }
    }
    return false;
  }
}
