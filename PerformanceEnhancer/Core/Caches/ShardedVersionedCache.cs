using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace PerformanceEnhancer.Core.Caches;

/// <summary>
/// Thread-safe sharded cache performing a single dictionary probe on hits
/// and misses via <see cref="CollectionsMarshal"/> under a per-shard lock.
/// Stores value-type entries with zero per-hit heap allocations.
/// </summary>
/// <typeparam name="TKey">Key type with clean equality.</typeparam>
/// <typeparam name="TValue">Cached value type.</typeparam>
public sealed class ShardedVersionedCache<TKey, TValue>
  where TKey : notnull {
  private struct Entry {
    public TValue Value;
    public int Version;
    public int Tick;
  }

  private sealed class Shard {
    public readonly Lock Gate = new();
    public readonly Dictionary<TKey, Entry> Map;

    public Shard(int initialCap, IEqualityComparer<TKey>? comparer) {
      Map = new Dictionary<TKey, Entry>(initialCap, comparer);
    }
  }

  private readonly Shard[] _shards;
  private readonly int _shardMask;
  private readonly int _maxPerShard;

  /// <summary>
  /// Initializes a sharded versioned cache.
  /// </summary>
  /// <param name="shardCount">Number of shards (must be power of 2).</param>
  /// <param name="totalCapacity">Maximum entries retained overall.</param>
  /// <param name="comparer">Optional key comparer.</param>
  public ShardedVersionedCache(
    int shardCount = 16,
    int totalCapacity = 8192,
    IEqualityComparer<TKey>? comparer = null) {
    if (shardCount < 1 || (shardCount & (shardCount - 1)) != 0) {
      throw new ArgumentOutOfRangeException(
        nameof(shardCount), "Must be a power of two.");
    }
    if (totalCapacity < shardCount) {
      throw new ArgumentOutOfRangeException(nameof(totalCapacity));
    }
    _shards = new Shard[shardCount];
    _shardMask = shardCount - 1;
    _maxPerShard = Math.Max(1, totalCapacity / shardCount);
    int initial = Math.Min(64, _maxPerShard);
    for (int i = 0; i < shardCount; i++) {
      _shards[i] = new Shard(initial, comparer);
    }
  }

  /// <summary>
  /// Looks up a value using a single hash probe, verifying both version
  /// equality and tick TTL.
  /// </summary>
  /// <param name="key">Cache key.</param>
  /// <param name="expectedVersion">Expected source version.</param>
  /// <param name="currentTick">Current simulation tick.</param>
  /// <param name="maxAgeTicks">Maximum allowed entry age in ticks.</param>
  /// <param name="value">Receives the cached value on hit.</param>
  /// <returns><c>true</c> on a valid cache hit.</returns>
  public bool TryGet(
    TKey key,
    int expectedVersion,
    int currentTick,
    int maxAgeTicks,
    out TValue value) {
    Shard shard = GetShard(key);
    lock (shard.Gate) {
      ref Entry entry = ref CollectionsMarshal.GetValueRefOrNullRef(
        shard.Map, key);
      if (!System.Runtime.CompilerServices.Unsafe.IsNullRef(ref entry) &&
          entry.Version == expectedVersion &&
          (uint)(currentTick - entry.Tick) <= (uint)maxAgeTicks) {
        value = entry.Value;
        return true;
      }
      value = default!;
      return false;
    }
  }

  /// <summary>
  /// Inserts or replaces a value in a single hash probe. Clears the target
  /// shard if its capacity bound is reached.
  /// </summary>
  /// <param name="key">Cache key.</param>
  /// <param name="value">Value to store.</param>
  /// <param name="version">Source version associated with value.</param>
  /// <param name="currentTick">Current simulation tick.</param>
  public void Set(TKey key, TValue value, int version, int currentTick) {
    Shard shard = GetShard(key);
    lock (shard.Gate) {
      if (shard.Map.Count >= _maxPerShard && !shard.Map.ContainsKey(key)) {
        shard.Map.Clear();
      }
      ref Entry entry = ref CollectionsMarshal.GetValueRefOrAddDefault(
        shard.Map, key, out _);
      entry.Value = value;
      entry.Version = version;
      entry.Tick = currentTick;
    }
  }

  /// <summary>
  /// Clears every shard immediately.
  /// </summary>
  public void Clear() {
    for (int i = 0; i < _shards.Length; i++) {
      lock (_shards[i].Gate) {
        _shards[i].Map.Clear();
      }
    }
  }

  private Shard GetShard(TKey key) {
    int hash = key.GetHashCode();
    return _shards[hash & _shardMask];
  }
}
